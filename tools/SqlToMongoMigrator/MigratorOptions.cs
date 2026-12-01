namespace SqlToMongoMigrator;

/// <summary>
/// Command-line options of the migrator.
///
/// <code>
/// dotnet run --project tools/SqlToMongoMigrator -- \
///   --sql "Server=localhost;Database=UserManagementDb;..." \
///   --mongo "mongodb://127.0.0.1:27017" \
///   --target-db UserManagementDb \
///   --batch-size 500
/// </code>
/// </summary>
public sealed class MigratorOptions
{
    /// <summary>SQL Server connection string of the source database.</summary>
    public string SqlConnectionString { get; set; } = string.Empty;

    /// <summary>MongoDB connection string of the target deployment.</summary>
    public string MongoConnectionString { get; set; } = string.Empty;

    /// <summary>Name of the target MongoDB database.</summary>
    public string TargetDatabase { get; set; } = "UserManagementDb";

    /// <summary>Number of documents written per bulk operation.</summary>
    public int BatchSize { get; set; } = 500;

    /// <summary>
    /// When true the tool only reports what it would do and does not write anything.
    /// </summary>
    public bool DryRun { get; set; }

    /// <summary>
    /// When true the existing documents are overwritten (the default). When false the
    /// tool refuses to touch a document that already exists.
    /// </summary>
    public bool Overwrite { get; set; } = true;

    /// <summary>
    /// Skips the verification pass at the end of the migration.
    /// </summary>
    public bool SkipVerification { get; set; }

    /// <summary>
    /// Drops the target collections before the migration. DANGEROUS - it only makes
    /// sense when the target database is a fresh one.
    /// </summary>
    public bool DropTarget { get; set; }

    /// <summary>
    /// Only migrates the users that were created after this instant (UTC). Used for
    /// the final "delta" run of an incremental migration.
    /// </summary>
    public DateTime? Since { get; set; }

    /// <summary>Prints the help text and exits.</summary>
    public bool Help { get; set; }

    /// <summary>
    /// Parses the command line. Returns false when the arguments are invalid (the
    /// caller prints the help text and exits with code 2).
    /// </summary>
    public static bool TryParse(string[] args, out MigratorOptions options, out string error)
    {
        options = new MigratorOptions();
        error = string.Empty;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];

            switch (arg)
            {
                case "--sql" or "-s":
                    if (!TryGetValue(args, ref i, out var sql)) { error = "--sql requires a value."; return false; }
                    options.SqlConnectionString = sql;
                    break;

                case "--mongo" or "-m":
                    if (!TryGetValue(args, ref i, out var mongo)) { error = "--mongo requires a value."; return false; }
                    options.MongoConnectionString = mongo;
                    break;

                case "--target-db" or "-d":
                    if (!TryGetValue(args, ref i, out var db)) { error = "--target-db requires a value."; return false; }
                    options.TargetDatabase = db;
                    break;

                case "--batch-size" or "-b":
                    if (!TryGetValue(args, ref i, out var batch) || !int.TryParse(batch, out var batchSize) || batchSize <= 0)
                    {
                        error = "--batch-size requires a positive integer.";
                        return false;
                    }
                    options.BatchSize = batchSize;
                    break;

                case "--since":
                    if (!TryGetValue(args, ref i, out var since) || !DateTime.TryParse(
                            since,
                            System.Globalization.CultureInfo.InvariantCulture,
                            System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal,
                            out var sinceUtc))
                    {
                        error = "--since requires an ISO-8601 timestamp.";
                        return false;
                    }
                    options.Since = sinceUtc;
                    break;

                case "--dry-run":
                    options.DryRun = true;
                    break;

                case "--no-overwrite":
                    options.Overwrite = false;
                    break;

                case "--skip-verification":
                    options.SkipVerification = true;
                    break;

                case "--drop-target":
                    options.DropTarget = true;
                    break;

                case "--help" or "-h" or "/?":
                    options.Help = true;
                    return true;

                default:
                    error = $"Unknown argument '{arg}'.";
                    return false;
            }
        }

        if (string.IsNullOrWhiteSpace(options.SqlConnectionString))
        {
            error = "--sql is required.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(options.MongoConnectionString))
        {
            error = "--mongo is required.";
            return false;
        }

        return true;
    }

    private static bool TryGetValue(string[] args, ref int index, out string value)
    {
        value = string.Empty;

        if (index + 1 >= args.Length)
        {
            return false;
        }

        index++;
        value = args[index];
        return true;
    }

    /// <summary>Prints the help text.</summary>
    public static void PrintHelp()
    {
        Console.WriteLine("""
            SqlToMongoMigrator - copies the User Management database from SQL Server to MongoDB.

            Usage:
              dotnet run --project tools/SqlToMongoMigrator -- [options]

            Options:
              -s, --sql <connection-string>   SQL Server connection string of the source database (required).
              -m, --mongo <connection-string>  MongoDB connection string of the target (required).
              -d, --target-db <name>           Name of the target MongoDB database (default: UserManagementDb).
              -b, --batch-size <n>             Documents per bulk write (default: 500).
                  --since <iso-8601>           Only migrate the rows changed after this UTC instant.
                  --dry-run                    Report what would be done without writing anything.
                  --no-overwrite               Keep the documents that already exist in MongoDB.
                  --skip-verification          Skip the verification pass at the end.
                  --drop-target                Drop the target collections first (DANGEROUS).
              -h, --help                      Show this help text.

            Examples:
              dotnet run --project tools/SqlToMongoMigrator -- \
                --sql "Server=localhost;Database=UserManagementDb;User Id=sa;Password=...;TrustServerCertificate=True" \
                --mongo "mongodb://127.0.0.1:27017" \
                --target-db UserManagementDb

            The tool is IDEMPOTENT: it upserts every row by its primary key, so it can be
            re-run safely. The verification pass compares the row counts of the source and
            the target and reports the differences.
            """);
    }
}
