namespace UserManagement.Api.Data.Mongo;

/// <summary>
/// Options for the MongoDB connection, bound from the <c>MongoDb</c> configuration
/// section. The connection string itself is NEVER stored in this class - it is read
/// from the standard <c>ConnectionStrings:MongoDb</c> key (or the
/// <c>MONGODB_URI</c> environment variable) so no secret has to be committed.
/// </summary>
public sealed class MongoDbOptions
{
    public const string SectionName = "MongoDb";

    /// <summary>
    /// The name of the database that holds the application data. Defaults to
    /// <c>UserManagementDb</c> - the same name the SQL Server database uses, so the
    /// migration tool and the operators can correlate the two.
    /// </summary>
    public string DatabaseName { get; set; } = "UserManagementDb";

    /// <summary>
    /// How long the driver waits for a server to become available. Zero means "use
    /// the driver default" (30 s).
    /// </summary>
    public int ServerSelectionTimeoutSeconds { get; set; } = 30;

    /// <summary>
    /// How long a single socket operation may take before it is aborted.
    /// </summary>
    public int ConnectTimeoutSeconds { get; set; } = 15;

    /// <summary>
    /// When true the driver creates the indexes described in <see cref="MongoIndexInitializer"/>
    /// on startup. Turning it off is only useful for a read-only replica.
    /// </summary>
    public bool EnsureIndexesOnStartup { get; set; } = true;
}
