using Microsoft.Data.SqlClient;
using MongoDB.Bson;
using MongoDB.Driver;
using UserManagement.Api.Data.Mongo;
using UserManagement.Api.Data.Mongo.Documents;
using UserManagement.Api.Entities;

namespace SqlToMongoMigrator;

/// <summary>
/// Reads the source tables of the SQL Server database and turns the rows into the
/// MongoDB documents of the application.
///
/// The reader uses a "keyset" pagination (ORDER BY Id) instead of OFFSET/FETCH: the
/// offset pagination gets slower and slower on big tables, and the keyset pagination
/// keeps a constant cost per batch and never skips nor repeats a row.
/// </summary>
internal sealed class SqlSourceReader : IDisposable
{
    private readonly SqlConnection _connection;
    private readonly MigratorOptions _options;

    public SqlSourceReader(MigratorOptions options)
    {
        _options = options;
        _connection = new SqlConnection(options.SqlConnectionString);
        _connection.Open();
    }

    /// <summary>Returns the number of rows of the given table (soft-deleted rows included).</summary>
    public async Task<long> CountAsync(string table, CancellationToken cancellationToken)
    {
        var sql = $"SELECT COUNT_BIG(*) FROM [{table}]";
        var sinceColumn = SinceColumn(table);

        if (_options.Since is not null && sinceColumn is not null)
        {
            sql += $" WHERE [{sinceColumn}] IS NULL OR [{sinceColumn}] >= @since";
        }

        await using var command = new SqlCommand(sql, _connection);
        if (_options.Since is not null && sinceColumn is not null)
        {
            command.Parameters.AddWithValue("@since", _options.Since.Value);
        }

        var result = await command.ExecuteScalarAsync(cancellationToken);
        return result is null or DBNull ? 0 : Convert.ToInt64(result);
    }

    /// <summary>
    /// The column that carries the "last change" timestamp of the table. The OCR scan
    /// records have no "UpdatedAt", so their "CreatedAt" is used instead.
    /// </summary>
    private string? SinceColumn(string table) => table switch
    {
        "OcrExtractionResults" => "CreatedAt",
        _ => "UpdatedAt"
    };

    /// <summary>
    /// Streams the users of the source database. The rows are written to the target
    /// through <paramref name="onBatch"/> so the memory usage stays bounded.
    /// </summary>
    public async Task MigrateUsersAsync(
        Func<IReadOnlyList<UserDocument>, CancellationToken, Task> onBatch,
        CancellationToken cancellationToken)
    {
        await StreamAsync(
            "Users",
            """
            SELECT [Id], [FullName], [FullNameSearch], [Email], [PhoneNumber], [DateOfBirth],
                   [Gender], [Address], [IsDeleted], [DeletedAt], [CreatedAt], [UpdatedAt]
            FROM [Users]
            """,
            reader =>
            {
                var user = new User
                {
                    Id = reader.GetGuid(0),
                    FullName = reader.GetString(1),
                    FullNameSearch = reader.GetString(2),
                    Email = reader.GetString(3),
                    PhoneNumber = reader.GetString(4),
                    DateOfBirth = ReadDateOnly(reader, 5),
                    Gender = reader.IsDBNull(6) ? null : (Gender)reader.GetByte(6),
                    Address = reader.IsDBNull(7) ? null : reader.GetString(7),
                    IsDeleted = reader.GetBoolean(8),
                    DeletedAt = ReadNullableDateTime(reader, 9),
                    CreatedAt = ReadDateTime(reader, 10),
                    UpdatedAt = ReadNullableDateTime(reader, 11)
                };

                return user.ToDocument();
            },
            onBatch,
            cancellationToken);
    }

    /// <summary>Streams the identity documents of the source database.</summary>
    public async Task MigrateDocumentsAsync(
        Func<IReadOnlyList<IdentityDocumentDocument>, CancellationToken, Task> onBatch,
        CancellationToken cancellationToken)
    {
        await StreamAsync(
            "IdentityDocuments",
            """
            SELECT [Id], [UserId], [DocumentType], [DocumentNumber], [IssuedDate], [ExpiryDate],
                   [FrontImagePublicId], [BackImagePublicId], [FrontImageVersion], [BackImageVersion],
                   [FrontImageWidth], [FrontImageHeight], [BackImageWidth], [BackImageHeight],
                   [CreatedAt], [UpdatedAt]
            FROM [IdentityDocuments]
            """,
            reader =>
            {
                var document = new IdentityDocument
                {
                    Id = reader.GetGuid(0),
                    UserId = reader.GetGuid(1),
                    DocumentType = (DocumentType)reader.GetByte(2),
                    DocumentNumber = reader.GetString(3),
                    IssuedDate = ReadDateOnly(reader, 4),
                    ExpiryDate = ReadDateOnly(reader, 5),
                    FrontImagePublicId = reader.GetString(6),
                    BackImagePublicId = reader.IsDBNull(7) ? null : reader.GetString(7),
                    FrontImageVersion = ReadNullableInt64(reader, 8),
                    BackImageVersion = ReadNullableInt64(reader, 9),
                    FrontImageWidth = ReadNullableInt32(reader, 10),
                    FrontImageHeight = ReadNullableInt32(reader, 11),
                    BackImageWidth = ReadNullableInt32(reader, 12),
                    BackImageHeight = ReadNullableInt32(reader, 13),
                    CreatedAt = ReadDateTime(reader, 14),
                    UpdatedAt = ReadNullableDateTime(reader, 15)
                };

                return document.ToDocument();
            },
            onBatch,
            cancellationToken);
    }

    /// <summary>Streams the OCR scan records of the source database.</summary>
    public async Task MigrateScansAsync(
        Func<IReadOnlyList<OcrExtractionResultDocument>, CancellationToken, Task> onBatch,
        CancellationToken cancellationToken)
    {
        await StreamAsync(
            "OcrExtractionResults",
            """
            SELECT [Id], [UserId], [ScanId], [DocumentType], [Status], [FrontImagePublicId],
                   [BackImagePublicId], [DocumentId], [RawResult], [ExtractedFields],
                   [ProcessingTimeMs], [ErrorMessage], [CreatedAt], [ExpiresAt]
            FROM [OcrExtractionResults]
            """,
            reader =>
            {
                var scan = new OcrExtractionResult
                {
                    Id = reader.GetGuid(0),
                    UserId = reader.GetGuid(1),
                    ScanId = reader.GetGuid(2),
                    DocumentType = (DocumentType)reader.GetByte(3),
                    Status = (OcrScanStatus)reader.GetByte(4),
                    FrontImagePublicId = reader.IsDBNull(5) ? null : reader.GetString(5),
                    BackImagePublicId = reader.IsDBNull(6) ? null : reader.GetString(6),
                    DocumentId = reader.IsDBNull(7) ? null : reader.GetGuid(7),
                    RawResult = reader.IsDBNull(8) ? null : reader.GetString(8),
                    ExtractedFields = reader.IsDBNull(9) ? null : reader.GetString(9),
                    ProcessingTimeMs = ReadNullableInt32(reader, 10),
                    ErrorMessage = reader.IsDBNull(11) ? null : reader.GetString(11),
                    CreatedAt = ReadDateTime(reader, 12),
                    ExpiresAt = ReadNullableDateTime(reader, 13)
                };

                return scan.ToDocument();
            },
            onBatch,
            cancellationToken);
    }

    /// <summary>
    /// Reads a table in batches and hands every batch over to the callback.
    /// </summary>
    private async Task StreamAsync<TDocument>(
        string table,
        string selectSql,
        Func<SqlDataReader, TDocument> map,
        Func<IReadOnlyList<TDocument>, CancellationToken, Task> onBatch,
        CancellationToken cancellationToken)
    {
        // The rows are read ordered by the primary key. The keyset pagination (as
        // opposed to OFFSET/FETCH) keeps a constant cost per batch and never skips nor
        // repeats a row, even while the table is being written to.
        var sql = $"{selectSql} ORDER BY [Id]";

        var sinceColumn = SinceColumn(table);
        if (_options.Since is not null && sinceColumn is not null)
        {
            sql += $" WHERE [{sinceColumn}] IS NULL OR [{sinceColumn}] >= @since";
        }

        await using var command = new SqlCommand(sql, _connection);
        if (_options.Since is not null && sinceColumn is not null)
        {
            command.Parameters.AddWithValue("@since", _options.Since.Value);
        }

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);

        var batch = new List<TDocument>(_options.BatchSize);

        while (await reader.ReadAsync(cancellationToken))
        {
            batch.Add(map(reader));

            if (batch.Count >= _options.BatchSize)
            {
                await onBatch(batch, cancellationToken);
                batch.Clear();
            }
        }

        if (batch.Count > 0)
        {
            await onBatch(batch, cancellationToken);
        }
    }

    // ---------- Value readers ----------

    private static DateOnly? ReadDateOnly(SqlDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal))
        {
            return null;
        }

        // The column type is "date", so the value has no time part.
        var value = reader.GetDateTime(ordinal);
        return DateOnly.FromDateTime(value);
    }

    private static DateTime ReadDateTime(SqlDataReader reader, int ordinal)
    {
        var value = reader.GetDateTime(ordinal);

        // SQL Server "datetime2" has no time zone: the application always wrote UTC
        // values, so the kind is set explicitly instead of being left "Unspecified".
        return DateTime.SpecifyKind(value, DateTimeKind.Utc);
    }

    private static DateTime? ReadNullableDateTime(SqlDataReader reader, int ordinal)
        => reader.IsDBNull(ordinal) ? null : ReadDateTime(reader, ordinal);

    private static int? ReadNullableInt32(SqlDataReader reader, int ordinal)
        => reader.IsDBNull(ordinal) ? null : reader.GetInt32(ordinal);

    private static long? ReadNullableInt64(SqlDataReader reader, int ordinal)
        => reader.IsDBNull(ordinal) ? null : reader.GetInt64(ordinal);

    public void Dispose() => _connection.Dispose();
}
