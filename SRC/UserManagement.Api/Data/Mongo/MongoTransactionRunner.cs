using MongoDB.Bson;
using MongoDB.Driver;

namespace UserManagement.Api.Data.Mongo;

/// <summary>
/// Runs a block of MongoDB operations as a single transaction when the deployment
/// supports it.
///
/// <para>
/// <b>Requirement:</b> multi-document transactions need a <b>replica set</b> or a
/// <b>sharded cluster</b>. A standalone <c>mongod</c> does NOT support them and the
/// driver raises <see cref="NotSupportedException"/>. The runner therefore probes the
/// server once at startup and falls back to a "best effort + compensation" strategy
/// when transactions are unavailable, so the application also runs on a plain local
/// <c>mongod</c> during development.
/// </para>
///
/// <para>
/// The fallback is implemented by the callers: they order the writes so that the
/// reversible one comes first and undo it if a later step fails. See
/// <c>UserService.SoftDeleteAsync</c> and <c>OcrService.ConfirmAsync</c>.
/// </para>
/// </summary>
public interface IMongoTransactionRunner
{
    /// <summary>
    /// True when the MongoDB deployment supports multi-document transactions
    /// (replica set or sharded cluster).
    /// </summary>
    bool SupportsTransactions { get; }

    /// <summary>
    /// Executes <paramref name="action"/> inside a transaction when possible.
    /// The session passed to the action is <c>null</c> in the fallback mode - the
    /// repositories accept a nullable session and then run the operation outside of a
    /// transaction.
    /// </summary>
    Task ExecuteAsync(Func<IClientSessionHandle?, CancellationToken, Task> action, CancellationToken cancellationToken = default);
}

/// <summary>
/// Default <see cref="IMongoTransactionRunner"/> implementation.
/// </summary>
public sealed class MongoTransactionRunner : IMongoTransactionRunner
{
    private readonly IMongoClient _client;
    private readonly ILogger<MongoTransactionRunner> _logger;
    private readonly SemaphoreSlim _probeLock = new(1, 1);
    private bool? _supportsTransactions;

    public MongoTransactionRunner(IMongoClient client, ILogger<MongoTransactionRunner> logger)
    {
        _client = client;
        _logger = logger;
    }

    public bool SupportsTransactions => _supportsTransactions ?? false;

    /// <summary>
    /// Probes the server once to find out whether it is a replica set member or a
    /// sharded cluster. The result is cached for the lifetime of the process.
    /// </summary>
    public async Task<bool> ProbeAsync(CancellationToken cancellationToken = default)
    {
        if (_supportsTransactions is not null)
        {
            return _supportsTransactions.Value;
        }

        await _probeLock.WaitAsync(cancellationToken);
        try
        {
            if (_supportsTransactions is not null)
            {
                return _supportsTransactions.Value;
            }

            try
            {
                // The "hello" command returns "setName" on a replica set member and
                // "msg: isdbgrid" on a sharded cluster router. A standalone server
                // returns neither.
                var admin = _client.GetDatabase("admin");
                var result = await admin.RunCommandAsync<BsonDocument>(
                    new BsonDocument("hello", 1),
                    cancellationToken: cancellationToken);

                var isReplicaSet = result.Contains("setName");
                var isSharded = result.TryGetValue("msg", out var msg) && msg == "isdbgrid";

                _supportsTransactions = isReplicaSet || isSharded;

                if (!_supportsTransactions.Value)
                {
                    _logger.LogWarning(
                        "This MongoDB deployment is a standalone server, so multi-document transactions are NOT available. " +
                        "The write operations that span several collections fall back to the compensating strategy. " +
                        "Run MongoDB as a single-node replica set (mongod --replSet rs0) to enable real transactions.");
                }
                else
                {
                    _logger.LogInformation(
                        "MongoDB supports multi-document transactions (replica set or sharded cluster).");
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not determine whether the MongoDB deployment supports transactions. Assuming it does not.");
                _supportsTransactions = false;
            }

            return _supportsTransactions.Value;
        }
        finally
        {
            _probeLock.Release();
        }
    }

    public async Task ExecuteAsync(Func<IClientSessionHandle?, CancellationToken, Task> action, CancellationToken cancellationToken = default)
    {
        if (!await ProbeAsync(cancellationToken))
        {
            // Standalone server: no transaction. The caller compensates.
            await action(null, cancellationToken);
            return;
        }

        using var session = await _client.StartSessionAsync(cancellationToken: cancellationToken);
        try
        {
            await session.WithTransactionAsync<object?>(
                async (s, ct) =>
                {
                    await action(s, ct);
                    return null;
                },
                new TransactionOptions(
                    readConcern: ReadConcern.Snapshot,
                    writeConcern: WriteConcern.WMajority,
                    readPreference: ReadPreference.Primary),
                cancellationToken);
        }
        catch (MongoCommandException ex) when (ex.Code == 20 &&
                                              ex.Message.Contains("Transaction numbers are only allowed"))
        {
            // The server turned out to be a standalone after all - fall back gracefully.
            _logger.LogWarning(ex, "The MongoDB server rejected the transaction. Falling back to the non-transactional path.");
            await action(null, cancellationToken);
        }
    }
}