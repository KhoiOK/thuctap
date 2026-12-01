using MongoDB.Driver;
using UserManagement.Api.Data.Mongo.Documents;

namespace SqlToMongoMigrator;

/// <summary>
/// Drives the whole migration: reads the source tables, writes the target collections
/// and verifies the result.
/// </summary>
internal static class MigrationRunner
{
    public static async Task RunAsync(MigratorOptions options, CancellationToken cancellationToken)
    {
        Console.WriteLine("=========================================================");
        Console.WriteLine(" SQL Server -> MongoDB migration");
        Console.WriteLine("=========================================================");
        Console.WriteLine($" Source    : {MaskConnectionString(options.SqlConnectionString)}");
        Console.WriteLine($" Target    : {MaskConnectionString(options.MongoConnectionString)}");
        Console.WriteLine($" Database  : {options.TargetDatabase}");
        Console.WriteLine($" Batch size: {options.BatchSize}");
        Console.WriteLine($" Mode      : {(options.DryRun ? "DRY RUN (nothing is written)" : "WRITE")}");
        Console.WriteLine();

        using var reader = new SqlSourceReader(options);
        using var writer = new MongoTargetWriter(options);

        // ---------- the source counts ----------

        Console.WriteLine("[1/5] Reading the source counts ...");
        var sourceUsers = await reader.CountAsync("Users", cancellationToken);
        var sourceDocuments = await reader.CountAsync("IdentityDocuments", cancellationToken);
        var sourceScans = await reader.CountAsync("OcrExtractionResults", cancellationToken);

        Console.WriteLine($"       Users               : {sourceUsers}");
        Console.WriteLine($"       IdentityDocuments   : {sourceDocuments}");
        Console.WriteLine($"       OcrExtractionResults: {sourceScans}");
        Console.WriteLine();

        if (options.DropTarget && !options.DryRun)
        {
            Console.WriteLine("       Dropping the target collections ...");
            await writer.DropAsync(cancellationToken);
        }

        if (!options.DryRun)
        {
            Console.WriteLine("[2/5] Creating the indexes of the target ...");
            await writer.EnsureIndexesAsync(cancellationToken);
            Console.WriteLine("       Done.");
        }
        else
        {
            Console.WriteLine("[2/5] Skipping the index creation (dry run).");
        }

        Console.WriteLine();

        // ---------- the migration ----------

        Console.WriteLine("[3/5] Migrating the users ...");
        var users = new WriteStatistics();
        await reader.MigrateUsersAsync(
            async (batch, ct) => users.Add(await WriteAsync(writer, options, batch, ct)),
            cancellationToken);
        Console.WriteLine($"       Inserted: {users.Inserted}, updated: {users.Modified}, unchanged: {users.Unchanged}");

        Console.WriteLine("[4/5] Migrating the identity documents ...");
        var documents = new WriteStatistics();
        await reader.MigrateDocumentsAsync(
            async (batch, ct) => documents.Add(await WriteAsync(writer, options, batch, ct)),
            cancellationToken);
        Console.WriteLine($"       Inserted: {documents.Inserted}, updated: {documents.Modified}, unchanged: {documents.Unchanged}");

        Console.WriteLine("[5/5] Migrating the OCR scan records ...");
        var scans = new WriteStatistics();
        await reader.MigrateScansAsync(
            async (batch, ct) => scans.Add(await WriteAsync(writer, options, batch, ct)),
            cancellationToken);
        Console.WriteLine($"       Inserted: {scans.Inserted}, updated: {scans.Modified}, unchanged: {scans.Unchanged}");
        Console.WriteLine();

        if (options.DryRun)
        {
            Console.WriteLine("Dry run finished - nothing was written.");
            return;
        }

        // ---------- the verification ----------

        if (options.SkipVerification)
        {
            Console.WriteLine("The verification was skipped (--skip-verification).");
            Console.WriteLine("The migration finished successfully.");
            return;
        }

        Console.WriteLine("Verification ...");
        var targetUsers = await writer.CountAsync<UserDocument>(cancellationToken);
        var targetDocuments = await writer.CountAsync<IdentityDocumentDocument>(cancellationToken);
        var targetScans = await writer.CountAsync<OcrExtractionResultDocument>(cancellationToken);

        var ok = true;
        ok &= Report("Users", sourceUsers, targetUsers);
        ok &= Report("IdentityDocuments", sourceDocuments, targetDocuments);
        ok &= Report("OcrExtractionResults", sourceScans, targetScans);

        Console.WriteLine();

        if (!ok)
        {
            throw new InvalidOperationException(
                "The migration verification failed: the target does not hold every source row.");
        }

        Console.WriteLine("The migration finished successfully.");
    }

    private static async Task<WriteStatistics> WriteAsync<TDocument>(
        MongoTargetWriter writer,
        MigratorOptions options,
        IReadOnlyList<TDocument> batch,
        CancellationToken cancellationToken)
    {
        if (options.DryRun)
        {
            return new WriteStatistics { Unchanged = batch.Count };
        }

        var result = await writer.WriteAsync(batch, cancellationToken);
        return new WriteStatistics
        {
            Inserted = result.Inserted,
            Modified = result.Modified,
            Unchanged = result.Unchanged
        };
    }

    private static bool Report(string label, long source, long target)
    {
        if (source == target)
        {
            Console.WriteLine($"       {label,-22} source {source,8} = target {target,8}  OK");
            return true;
        }

        Console.WriteLine($"       {label,-22} source {source,8} != target {target,8}  MISMATCH");
        return false;
    }

    /// <summary>
    /// Hides the credentials of a connection string so it can be printed in the log.
    /// </summary>
    private static string MaskConnectionString(string connectionString)
    {
        var parts = connectionString.Split(';', StringSplitOptions.RemoveEmptyEntries);
        var masked = new List<string>(parts.Length);

        foreach (var part in parts)
        {
            var separator = part.IndexOf('=');
            if (separator <= 0)
            {
                masked.Add(part);
                continue;
            }

            var key = part[..separator];

            var isSecret = key.Contains("Password", StringComparison.OrdinalIgnoreCase)
                           || key.Contains("Pwd", StringComparison.OrdinalIgnoreCase)
                           || key.Contains("User Id", StringComparison.OrdinalIgnoreCase)
                           || key.Contains("Uid", StringComparison.OrdinalIgnoreCase)
                           || key.Contains("Account", StringComparison.OrdinalIgnoreCase)
                           || key.Contains("Key", StringComparison.OrdinalIgnoreCase);

            masked.Add(isSecret ? $"{key}=***" : part);
        }

        return string.Join(";", masked);
    }
}

/// <summary>The counters of a bulk write.</summary>
internal sealed class WriteStatistics
{
    public long Inserted { get; set; }

    public long Modified { get; set; }

    public long Unchanged { get; set; }

    public void Add(WriteStatistics other)
    {
        Inserted += other.Inserted;
        Modified += other.Modified;
        Unchanged += other.Unchanged;
    }
}
