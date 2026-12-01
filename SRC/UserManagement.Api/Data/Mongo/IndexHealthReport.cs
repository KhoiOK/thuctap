namespace UserManagement.Api.Data.Mongo;

/// <summary>
/// The result of the index initialization. It distinguishes the REQUIRED indexes
/// (the unique ones that enforce a business rule) from the OPTIONAL ones (the ones
/// that only improve the performance), so the readiness probe can refuse traffic
/// when a uniqueness rule is not actually enforced.
/// </summary>
public sealed class IndexHealthReport
{
    private readonly List<string> _missingRequired = new();
    private readonly List<string> _failedRequired = new();
    private readonly List<string> _failedOptional = new();
    private readonly List<string> _created = new();

    /// <summary>True when every required index exists.</summary>
    public bool IsReady => _missingRequired.Count == 0 && _failedRequired.Count == 0;

    /// <summary>The names of the required indexes that do not exist.</summary>
    public IReadOnlyList<string> MissingRequired => _missingRequired;

    /// <summary>The names of the required indexes whose creation failed.</summary>
    public IReadOnlyList<string> FailedRequired => _failedRequired;

    /// <summary>The names of the optional indexes whose creation failed.</summary>
    public IReadOnlyList<string> FailedOptional => _failedOptional;

    /// <summary>The names of the indexes that were created during this run.</summary>
    public IReadOnlyList<string> Created => _created;

    /// <summary>A compact summary for the health endpoint. It contains no PII.</summary>
    public object Summary => new
    {
        ready = IsReady,
        missingRequired = _missingRequired,
        failedRequired = _failedRequired,
        failedOptional = _failedOptional,
        created = _created.Count
    };

    internal void MarkCreated(string name) => _created.Add(name);

    internal void MarkMissingRequired(string name) => _missingRequired.Add(name);

    internal void MarkFailedRequired(string name, string error)
    {
        _failedRequired.Add(name);
        _failedOptional.Add($"{name}: {error}");
    }

    internal void MarkFailedOptional(string name, string error) => _failedOptional.Add($"{name}: {error}");

    /// <summary>
    /// Marks the whole initialization as failed (e.g. the database was unreachable).
    /// Every required index is then considered missing.
    /// </summary>
    public void MarkFailed(string error)
    {
        _failedRequired.Add($"initialization: {error}");
    }
}
