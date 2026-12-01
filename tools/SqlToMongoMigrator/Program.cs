using MongoDB.Driver;
using SqlToMongoMigrator;
using UserManagement.Api.Data.Mongo.Documents;

// ---------------------------------------------------------------------------
// SqlToMongoMigrator
//
// Copies the User Management database from SQL Server to MongoDB.
//
// The migration is:
//   - BATCHED   : the rows are read in batches of "--batch-size" documents,
//   - IDEMPOTENT: every row is upserted by its GUID, so the tool can be re-run safely,
//   - VERIFIED  : at the end the tool compares the row counts and reports the gaps.
//
// The order of the tables matters for the referential integrity: the users first, then
// the identity documents, then the OCR scan records.
// ---------------------------------------------------------------------------

if (!MigratorOptions.TryParse(args, out var options, out var error))
{
    Console.Error.WriteLine($"Error: {error}");
    Console.Error.WriteLine();
    MigratorOptions.PrintHelp();
    return 2;
}

if (options.Help)
{
    MigratorOptions.PrintHelp();
    return 0;
}

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cancellation.Cancel();
};

try
{
    await MigrationRunner.RunAsync(options, cancellation.Token);
    return 0;
}
catch (OperationCanceledException)
{
    Console.Error.WriteLine("The migration was cancelled.");
    return 130;
}
catch (Exception ex)
{
    Console.Error.WriteLine($"The migration FAILED: {ex.GetType().Name}: {ex.Message}");
    Console.Error.WriteLine(ex.StackTrace);
    return 1;
}
