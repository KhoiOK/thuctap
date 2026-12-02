using UserManagement.Api.Data.Mongo.Repositories;

namespace UserManagement.Api.Services;

/// <summary>
/// The configuration of the idempotency.
/// </summary>
public class IdempotencyOptions
{
    public const string SectionName = "Idempotency";

    /// <summary>
    /// How long the answer of a request is remembered. A client that retries
    /// after this window gets a new record - which is the correct behaviour:
    /// the retry of a very old request is a new request, not a replay.
    /// </summary>
    public int TtlHours { get; set; } = 24;

    /// <summary>
    /// The longest accepted idempotency key. A longer value is rejected with a
    /// 400 instead of being stored: the key ends up in an index, and an
    /// unbounded key is a way to fill the collection.
    /// </summary>
    public int MaxKeyLength { get; set; } = 128;

    /// <summary>
    /// Validates the key of the request.
    /// </summary>
    /// <param name="idempotencyKey">The raw value of the header.</param>
    /// <param name="maxLength">The longest accepted value.</param>
    /// <returns>
    /// The normalized key, or <c>null</c> when the request carries no key. A
    /// key that is present but invalid throws a
    /// <see cref="Exceptions.ValidationException"/>.
    /// </returns>
    public static string? ValidateKey(string? idempotencyKey, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            return null;
        }

        var key = idempotencyKey.Trim();

        if (key.Length > maxLength)
        {
            throw new Exceptions.ValidationException(new Dictionary<string, string[]>
            {
                ["Idempotency-Key"] = new[] { $"Độ dài tối đa của Idempotency-Key là {maxLength} ký tự." }
            });
        }

        // The key ends up in a log line and in an index. Only the characters
        // that are safe in both are accepted.
        foreach (var character in key)
        {
            var isAllowed = character is (>= 'a' and <= 'z')
                or (>= 'A' and <= 'Z')
                or (>= '0' and <= '9')
                or '-'
                or '_'
                or '.'
                or ':';

            if (!isAllowed)
            {
                throw new Exceptions.ValidationException(new Dictionary<string, string[]>
                {
                    ["Idempotency-Key"] = new[]
                    {
                        "Idempotency-Key chỉ được chứa chữ cái, chữ số và các ký tự '-', '_', '.', ':'."
                    }
                });
            }
        }

        return key;
    }
}

/// <summary>
/// Makes a create operation **idempotent**: a request that carries an
/// <c>Idempotency-Key</c> header is answered at most once.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why.</b> A network timeout is ambiguous: the client does not know whether
/// the server processed the request. The safe answer is to retry - but a plain
/// retry of a POST creates a SECOND record. With an idempotency key the retry
/// returns the answer of the first request instead of performing the operation
/// again.
/// </para>
/// <para>
/// <b>The scope.</b> The key is scoped by the actor and the operation, so two
/// callers may use the same key value without colliding, and the same caller
/// may reuse a key for two different operations without one shadowing the
/// other.
/// </para>
/// <para>
/// <b>What is stored.</b> Only the identifiers and the status code - never the
/// personal data of the created person. A replay returns the identifier and
/// the client reads the record through the normal endpoint.
/// </para>
/// </remarks>
public interface IIdempotencyService
{
    /// <summary>
    /// Returns the stored answer of the key, or <c>null</c> when the key was
    /// never used.
    /// </summary>
    Task<IdempotencyResult?> TryGetAsync(
        string? idempotencyKey,
        string operation,
        CancellationToken cancellationToken);

    /// <summary>
    /// Stores the answer of the key so that a later replay returns it.
    /// </summary>
    /// <returns>
    /// True when the answer was stored, false when another request with the
    /// same key won the race.
    /// </returns>
    Task<bool> TryStoreAsync(
        string? idempotencyKey,
        string operation,
        int statusCode,
        string? resourceId,
        CancellationToken cancellationToken);
}

/// <summary>
/// The default implementation of <see cref="IIdempotencyService"/>.
/// </summary>
public sealed class IdempotencyService : IIdempotencyService
{
    private readonly IIdempotencyRepository _repository;
    private readonly ICurrentActorAccessor _currentActor;
    private readonly IdempotencyOptions _options;
    private readonly ILogger<IdempotencyService> _logger;

    public IdempotencyService(
        IIdempotencyRepository repository,
        ICurrentActorAccessor currentActor,
        Microsoft.Extensions.Options.IOptions<IdempotencyOptions> options,
        ILogger<IdempotencyService> logger)
    {
        _repository = repository;
        _currentActor = currentActor;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<IdempotencyResult?> TryGetAsync(
        string? idempotencyKey,
        string operation,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            return null;
        }

        var scope = BuildScope(idempotencyKey, operation);
        var stored = await _repository.TryGetAsync(scope, cancellationToken);

        if (!stored.Found)
        {
            return null;
        }

        _logger.LogInformation(
            "The idempotency key {Scope} was replayed (status {StatusCode}).",
            scope,
            stored.StatusCode);

        return stored;
    }

    public async Task<bool> TryStoreAsync(
        string? idempotencyKey,
        string operation,
        int statusCode,
        string? resourceId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            // No key: the operation is simply not idempotent. That is the normal
            // case and it is not an error.
            return true;
        }

        var scope = BuildScope(idempotencyKey, operation);
        var ttl = TimeSpan.FromHours(Math.Max(1, _options.TtlHours));

        var stored = await _repository.TryStoreAsync(
            scope,
            _currentActor.Id?.ToString() ?? "anonymous",
            operation,
            statusCode,
            resourceId,
            ttl,
            cancellationToken);

        if (!stored)
        {
            _logger.LogWarning(
                "The idempotency key {Scope} is already in use: another request won the race.",
                scope);
        }

        return stored;
    }

    /// <summary>
    /// Builds the scope of the key: the actor, the operation and the key value.
    /// </summary>
    /// <remarks>
    /// The key is hashed into the scope, so a long or a weird key cannot bloat
    /// the index and cannot inject a separator into the scope.
    /// </remarks>
    private string BuildScope(string idempotencyKey, string operation)
    {
        var actor = _currentActor.Id?.ToString() ?? "anonymous";

        var hash = System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(idempotencyKey.Trim()));

        var keyHash = Convert.ToHexString(hash).ToLowerInvariant();

        return $"{actor}:{operation}:{keyHash}";
    }
}
