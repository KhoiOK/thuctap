using MongoDB.Driver;
using UserManagement.Api.Auth;
using UserManagement.Api.Data.Mongo.Documents;

namespace UserManagement.Api.Data.Mongo;

/// <summary>
/// Creates the indexes of the application. The operation is idempotent: MongoDB
/// <c>createIndex</c> is a no-op when an index with the same name and the same
/// specification already exists, so the initializer can run on every startup.
///
/// <para>
/// <b>PHASE 2 CHANGE - required vs optional.</b> A REQUIRED index enforces a business
/// rule (a unique index). When one of them cannot be created - typically because the
/// collection already contains duplicates - the application must not serve traffic,
/// because the rule would only exist in the racy application-level pre-check. The
/// failure is therefore reported through the returned <see cref="IndexHealthReport"/>,
/// and the readiness probe answers 503.
/// </para>
///
/// <para>
/// An OPTIONAL index only improves the query performance. Its failure is logged and
/// does not block the traffic.
/// </para>
///
/// <para>
/// The index set mirrors the SQL Server design 1:1:
///
/// | SQL Server                                  | MongoDB                                          |
/// |--------------------------------------------|--------------------------------------------------|
/// | UX_Users_Email (filtered IsDeleted = 0)   | UX_Users_Email (partial filter isDeleted = false) |
/// | UX_Users_PhoneNumber (filtered)            | UX_Users_PhoneNumber (partial filter)             |
/// | IX_Users_FullName (FullName, Id)           | IX_Users_FullName                                 |
/// | IX_Users_CreatedAt (CreatedAt, Id)         | IX_Users_CreatedAt                                |
/// | UX_IdentityDocuments_UserId_DocumentType   | UX_IdentityDocuments_UserId_DocumentType          |
/// | UX_IdentityDocuments_Type_Number           | UX_IdentityDocuments_Type_Number                  |
/// | UX_OcrExtractionResults_ScanId             | UX_OcrExtractionResults_ScanId                    |
/// | IX_OcrExtractionResults_UserId_CreatedAt   | IX_OcrExtractionResults_UserId_CreatedAt          |
/// | IX_OcrExtractionResults_Status_ExpiresAt   | IX_OcrExtractionResults_Status_ExpiresAt          |
/// </para>
/// </summary>
public sealed class MongoIndexInitializer
{
    private readonly IMongoDbContext _context;
    private readonly ILogger<MongoIndexInitializer> _logger;

    public MongoIndexInitializer(IMongoDbContext context, ILogger<MongoIndexInitializer> logger)
    {
        _context = context;
        _logger = logger;
    }

    /// <summary>
    /// Creates every index of the application. Safe to call on every startup.
    /// </summary>
    /// <returns>
    /// A report that tells the readiness probe whether every REQUIRED index exists.
    /// </returns>
    public async Task<IndexHealthReport> InitializeAsync(CancellationToken cancellationToken = default)
    {
        var report = new IndexHealthReport();

        await EnsureUserIndexesAsync(report, cancellationToken);
        await EnsureIdentityDocumentIndexesAsync(report, cancellationToken);
        await EnsureOcrIndexesAsync(report, cancellationToken);
        await EnsureAccountIndexesAsync(report, cancellationToken);
        await EnsurePhase2IndexesAsync(report, cancellationToken);
        await EnsurePhase6IndexesAsync(report, cancellationToken);

        if (!report.IsReady)
        {
            _logger.LogError(
                "The REQUIRED MongoDB indexes are missing ({Missing}) or failed ({Failed}). " +
                "The uniqueness rules are NOT enforced. Run the duplicate-detection script and create the indexes by hand. " +
                "The readiness probe will report 'not ready' until this is fixed.",
                string.Join(", ", report.MissingRequired),
                string.Join(", ", report.FailedRequired));
        }
        else
        {
            _logger.LogInformation(
                "All required MongoDB indexes are in place ({Created} created during this run).",
                report.Created.Count);
        }

        return report;
    }

    private async Task EnsureUserIndexesAsync(IndexHealthReport report, CancellationToken cancellationToken)
    {
        var users = _context.GetCollection<UserDocument>();

        // Only the documents that are NOT soft-deleted take part in the uniqueness rule.
        // A partial (filtered) unique index is the exact MongoDB equivalent of the
        // SQL Server "CREATE UNIQUE INDEX ... WHERE IsDeleted = 0".
        //
        // Null / missing field behaviour: "isDeleted" is a non-nullable bool and is
        // always written explicitly, so the partial filter never silently skips a
        // document. The same holds for "email" and "phoneNumber", which are non-empty
        // strings (an empty string is still a value for a unique index, so it cannot
        // create a "multiple missing values" loophole).
        var activeOnly = Builders<UserDocument>.Filter.Eq(u => u.IsDeleted, false);

        // UX_Users_Email - REQUIRED (BR-01).
        await CreateAsync(report, users, new CreateIndexModel<UserDocument>(
            Builders<UserDocument>.IndexKeys.Ascending(u => u.Email),
            new CreateIndexOptions<UserDocument>
            {
                Name = "UX_Users_Email",
                Unique = true,
                PartialFilterExpression = activeOnly
            }), required: true, cancellationToken);

        // UX_Users_PhoneNumber - REQUIRED (BR-02).
        await CreateAsync(report, users, new CreateIndexModel<UserDocument>(
            Builders<UserDocument>.IndexKeys.Ascending(u => u.PhoneNumber),
            new CreateIndexOptions<UserDocument>
            {
                Name = "UX_Users_PhoneNumber",
                Unique = true,
                PartialFilterExpression = activeOnly
            }), required: true, cancellationToken);

        // IX_Users_FullName - supports the "fullName" sort and the name search.
        await CreateAsync(report, users, new CreateIndexModel<UserDocument>(
            Builders<UserDocument>.IndexKeys.Ascending(u => u.FullName).Ascending(u => u.Id),
            new CreateIndexOptions { Name = "IX_Users_FullName" }), required: false, cancellationToken);

        // IX_Users_CreatedAt - supports the default sort (createdAt desc).
        await CreateAsync(report, users, new CreateIndexModel<UserDocument>(
            Builders<UserDocument>.IndexKeys.Ascending(u => u.CreatedAt).Ascending(u => u.Id),
            new CreateIndexOptions { Name = "IX_Users_CreatedAt" }), required: false, cancellationToken);

        // IX_Users_Email_Search / IX_Users_PhoneNumber_Search - the keyword search hits
        // the email and the phone number with a case-insensitive regex, which cannot use
        // a plain b-tree index. These single-field indexes still help the equality part
        // of the query (phone number is often matched exactly).
        await CreateAsync(report, users, new CreateIndexModel<UserDocument>(
            Builders<UserDocument>.IndexKeys.Ascending(u => u.Email),
            new CreateIndexOptions { Name = "IX_Users_Email_Active" }), required: false, cancellationToken);

        // IX_Users_IsDeleted - supports the "active only" filter that every query adds.
        await CreateAsync(report, users, new CreateIndexModel<UserDocument>(
            Builders<UserDocument>.IndexKeys.Ascending(u => u.IsDeleted),
            new CreateIndexOptions { Name = "IX_Users_IsDeleted" }), required: false, cancellationToken);
    }

    private async Task EnsureIdentityDocumentIndexesAsync(IndexHealthReport report, CancellationToken cancellationToken)
    {
        var documents = _context.GetCollection<IdentityDocumentDocument>();

        // UX_IdentityDocuments_UserId_DocumentType - at most one document of each type
        // per user (BR-06). This index is NOT partial: identity documents have no
        // soft-delete flag, they are removed physically. REQUIRED.
        await CreateAsync(report, documents, new CreateIndexModel<IdentityDocumentDocument>(
            Builders<IdentityDocumentDocument>.IndexKeys
                .Ascending(d => d.UserId)
                .Ascending(d => d.DocumentType),
            new CreateIndexOptions
            {
                Name = "UX_IdentityDocuments_UserId_DocumentType",
                Unique = true
            }), required: true, cancellationToken);

        // UX_IdentityDocuments_Type_Number - the (type, number) pair is unique across
        // the WHOLE system (BR-11), not per user. REQUIRED.
        await CreateAsync(report, documents, new CreateIndexModel<IdentityDocumentDocument>(
            Builders<IdentityDocumentDocument>.IndexKeys
                .Ascending(d => d.DocumentType)
                .Ascending(d => d.DocumentNumber),
            new CreateIndexOptions
            {
                Name = "UX_IdentityDocuments_Type_Number",
                Unique = true
            }), required: true, cancellationToken);

        // IX_IdentityDocuments_UserId - supports "list the documents of a user".
        await CreateAsync(report, documents, new CreateIndexModel<IdentityDocumentDocument>(
            Builders<IdentityDocumentDocument>.IndexKeys.Ascending(d => d.UserId),
            new CreateIndexOptions { Name = "IX_IdentityDocuments_UserId" }), required: false, cancellationToken);
    }

    private async Task EnsureOcrIndexesAsync(IndexHealthReport report, CancellationToken cancellationToken)
    {
        var scans = _context.GetCollection<OcrExtractionResultDocument>();

        // UX_OcrExtractionResults_ScanId - the scan id is the public handle of a scan.
        await CreateAsync(report, scans, new CreateIndexModel<OcrExtractionResultDocument>(
            Builders<OcrExtractionResultDocument>.IndexKeys.Ascending(o => o.ScanId),
            new CreateIndexOptions<OcrExtractionResultDocument>
            {
                Name = "UX_OcrExtractionResults_ScanId",
                Unique = true
            }), required: true, cancellationToken);

        // IX_OcrExtractionResults_UserId_CreatedAt - the scan history of a user.
        await CreateAsync(report, scans, new CreateIndexModel<OcrExtractionResultDocument>(
            Builders<OcrExtractionResultDocument>.IndexKeys
                .Ascending(o => o.UserId)
                .Descending(o => o.CreatedAt),
            new CreateIndexOptions { Name = "IX_OcrExtractionResults_UserId_CreatedAt" }), required: false, cancellationToken);

        // IX_OcrExtractionResults_Status_ExpiresAt - drives the cleanup job: it looks
        // for the scans that are still "Completed"/"Failed" and whose expiry date has
        // passed (BR-15).
        await CreateAsync(report, scans, new CreateIndexModel<OcrExtractionResultDocument>(
            Builders<OcrExtractionResultDocument>.IndexKeys
                .Ascending(o => o.Status)
                .Ascending(o => o.ExpiresAt),
            new CreateIndexOptions { Name = "IX_OcrExtractionResults_Status_ExpiresAt" }), required: false, cancellationToken);
    }

    /// <summary>
    /// The indexes of the login accounts and the refresh tokens (Phase 1).
    /// </summary>
    private async Task EnsureAccountIndexesAsync(IndexHealthReport report, CancellationToken cancellationToken)
    {
        var accounts = _context.GetCollection<AccountDocument>();

        // UX_Accounts_UsernameNormalized - the login name is unique. REQUIRED: two
        // accounts with the same name would make the login ambiguous.
        await CreateAsync(report, accounts, new CreateIndexModel<AccountDocument>(
            Builders<AccountDocument>.IndexKeys.Ascending(a => a.UsernameNormalized),
            new CreateIndexOptions<AccountDocument>
            {
                Name = "UX_Accounts_UsernameNormalized",
                Unique = true
            }), required: true, cancellationToken);

        // IX_Accounts_UserId - supports "the account of this person".
        await CreateAsync(report, accounts, new CreateIndexModel<AccountDocument>(
            Builders<AccountDocument>.IndexKeys.Ascending(a => a.UserId),
            new CreateIndexOptions { Name = "IX_Accounts_UserId" }), required: false, cancellationToken);

        var tokens = _context.GetCollection<RefreshTokenDocument>();

        // UX_RefreshTokens_TokenHash - the lookup of a presented refresh token.
        await CreateAsync(report, tokens, new CreateIndexModel<RefreshTokenDocument>(
            Builders<RefreshTokenDocument>.IndexKeys.Ascending(t => t.TokenHash),
            new CreateIndexOptions<RefreshTokenDocument>
            {
                Name = "UX_RefreshTokens_TokenHash",
                Unique = true
            }), required: true, cancellationToken);

        // IX_RefreshTokens_AccountId / IX_RefreshTokens_ExpiresAt - the revocation and
        // the purge of the expired tokens.
        await CreateAsync(report, tokens, new CreateIndexModel<RefreshTokenDocument>(
            Builders<RefreshTokenDocument>.IndexKeys.Ascending(t => t.AccountId),
            new CreateIndexOptions { Name = "IX_RefreshTokens_AccountId" }), required: false, cancellationToken);

        await CreateAsync(report, tokens, new CreateIndexModel<RefreshTokenDocument>(
            Builders<RefreshTokenDocument>.IndexKeys.Ascending(t => t.ExpiresAt),
            new CreateIndexOptions { Name = "IX_RefreshTokens_ExpiresAt" }), required: false, cancellationToken);
    }

    /// <summary>
    /// The indexes of the Phase 2 collections: the audit trail and the quarantine.
    /// </summary>
    private async Task EnsurePhase2IndexesAsync(IndexHealthReport report, CancellationToken cancellationToken)
    {
        var auditLogs = _context.GetCollection<AuditLogDocument>();

        // IX_AuditLogs_EntityType_EntityId_OccurredAt - "what happened to this record?".
        await CreateAsync(report, auditLogs, new CreateIndexModel<AuditLogDocument>(
            Builders<AuditLogDocument>.IndexKeys
                .Ascending(a => a.EntityType)
                .Ascending(a => a.EntityId)
                .Descending(a => a.OccurredAt),
            new CreateIndexOptions { Name = "IX_AuditLogs_EntityType_EntityId_OccurredAt" }), required: false, cancellationToken);

        // IX_AuditLogs_ActorId_OccurredAt - "what did this admin do?".
        await CreateAsync(report, auditLogs, new CreateIndexModel<AuditLogDocument>(
            Builders<AuditLogDocument>.IndexKeys
                .Ascending(a => a.ActorId)
                .Descending(a => a.OccurredAt),
            new CreateIndexOptions { Name = "IX_AuditLogs_ActorId_OccurredAt" }), required: false, cancellationToken);

        // IX_AuditLogs_OccurredAt - the retention job (the trail is pruned after N days).
        await CreateAsync(report, auditLogs, new CreateIndexModel<AuditLogDocument>(
            Builders<AuditLogDocument>.IndexKeys.Ascending(a => a.OccurredAt),
            new CreateIndexOptions { Name = "IX_AuditLogs_OccurredAt" }), required: false, cancellationToken);

        var quarantine = _context.GetCollection<DeletedIdentityDocumentDocument>();

        // IX_DeletedIdentityDocuments_UserId - the restore path and the per-user listing.
        await CreateAsync(report, quarantine, new CreateIndexModel<DeletedIdentityDocumentDocument>(
            Builders<DeletedIdentityDocumentDocument>.IndexKeys.Ascending(d => d.UserId),
            new CreateIndexOptions { Name = "IX_DeletedIdentityDocuments_UserId" }), required: false, cancellationToken);

        // IX_DeletedIdentityDocuments_DeletedAt - the retention job of the quarantine.
        await CreateAsync(report, quarantine, new CreateIndexModel<DeletedIdentityDocumentDocument>(
            Builders<DeletedIdentityDocumentDocument>.IndexKeys.Ascending(d => d.DeletedAt),
            new CreateIndexOptions { Name = "IX_DeletedIdentityDocuments_DeletedAt" }), required: false, cancellationToken);

        await EnsurePhase4IndexesAsync(report, cancellationToken);
    }

    /// <summary>
    /// The indexes of the Phase 4 collections: the idempotency records.
    /// </summary>
    /// <remarks>
    /// The unique index on the scope is the mechanism that makes the idempotency
    /// work: two concurrent requests with the same key race on this index and
    /// exactly one of them wins.
    /// </remarks>
    private async Task EnsurePhase4IndexesAsync(IndexHealthReport report, CancellationToken cancellationToken)
    {
        var idempotency = _context.GetCollection<IdempotencyRecordDocument>();

        // UX_IdempotencyRecords_Scope - the uniqueness of an idempotency key.
        // It is REQUIRED: without it two requests with the same key would both
        // create a record, and the idempotency would be a lie.
        await CreateAsync(report, idempotency, new CreateIndexModel<IdempotencyRecordDocument>(
            Builders<IdempotencyRecordDocument>.IndexKeys.Ascending(i => i.Scope),
            new CreateIndexOptions { Name = "UX_IdempotencyRecords_Scope", Unique = true }), required: true, cancellationToken);

        // TTL_IdempotencyRecords_ExpiresAt - MongoDB removes the expired records
        // on its own, so the collection does not grow without bound.
        await CreateAsync(report, idempotency, new CreateIndexModel<IdempotencyRecordDocument>(
            Builders<IdempotencyRecordDocument>.IndexKeys.Ascending(i => i.ExpiresAt),
            new CreateIndexOptions
            {
                Name = "TTL_IdempotencyRecords_ExpiresAt",
                ExpireAfter = TimeSpan.Zero
            }), required: false, cancellationToken);
    }

    /// <summary>
    /// The indexes of the Phase 6 collection: the durable queue of the pending asset
    /// deletions.
    /// </summary>
    /// <remarks>
    /// <para>
    /// UX_PendingFileDeletions_PublicIdKey - the idempotency of the queue. WITHOUT
    /// this index two delete paths that race (or a retry that runs while the original
    /// request is still in flight) would create two records for the same asset, and
    /// the second one would stay in the queue forever because the first one already
    /// removed it. It is REQUIRED for the same reason as the other unique indexes:
    /// it enforces a business rule, not a performance hint.
    /// </para>
    /// <para>
    /// IX_PendingFileDeletions_AbandonedAt_CreatedAt - drives the retry job, which
    /// reads the records that were NOT abandoned, oldest first.
    /// </para>
    /// </remarks>
    private async Task EnsurePhase6IndexesAsync(IndexHealthReport report, CancellationToken cancellationToken)
    {
        var pending = _context.GetCollection<PendingFileDeletionDocument>();

        await CreateAsync(report, pending, new CreateIndexModel<PendingFileDeletionDocument>(
            Builders<PendingFileDeletionDocument>.IndexKeys.Ascending(p => p.PublicIdKey),
            new CreateIndexOptions<PendingFileDeletionDocument>
            {
                Name = "UX_PendingFileDeletions_PublicIdKey",
                Unique = true
            }), required: true, cancellationToken);

        await CreateAsync(report, pending, new CreateIndexModel<PendingFileDeletionDocument>(
            Builders<PendingFileDeletionDocument>.IndexKeys
                .Ascending(p => p.AbandonedAt)
                .Ascending(p => p.CreatedAt),
            new CreateIndexOptions { Name = "IX_PendingFileDeletions_AbandonedAt_CreatedAt" }), required: false, cancellationToken);
    }

    /// <summary>
    /// Creates one index and classifies the outcome. A REQUIRED index that fails is    /// recorded as "missing" as well, so the readiness probe reports it.
    /// </summary>
    private async Task CreateAsync<T>(
        IndexHealthReport report,
        IMongoCollection<T> collection,
        CreateIndexModel<T> model,
        bool required,
        CancellationToken cancellationToken)
    {
        try
        {
            var name = await collection.Indexes.CreateOneAsync(model, cancellationToken: cancellationToken);
            report.MarkCreated(name);
            _logger.LogDebug("The index {IndexName} is in place.", name);
        }
        catch (MongoCommandException ex) when (ex.Code == 85 || ex.Code == 86)
        {
            // 85 = IndexOptionsConflict (an index with the same name but a different
            //       specification already exists), 86 = IndexKeySpecsConflict.
            // Both mean the index is NOT what the application expects.
            var message = $"The index '{model.Options.Name}' conflicts with an existing index: {ex.Message}";
            if (required)
            {
                report.MarkMissingRequired(model.Options.Name!);
                report.MarkFailedRequired(model.Options.Name!, ex.Message);
                _logger.LogError(message);
            }
            else
            {
                report.MarkFailedOptional(model.Options.Name!, ex.Message);
                _logger.LogWarning(message);
            }
        }
        catch (MongoCommandException ex) when (ex.Code == 11000 || ex.Code == 11001)
        {
            // 11000 = DuplicateKey. The collection already contains the duplicates that
            // the unique index would forbid. The index CANNOT be created and the
            // business rule stays unenforced.
            var message = $"The index '{model.Options.Name}' cannot be created because the collection contains duplicates: {ex.Message}";
            if (required)
            {
                report.MarkMissingRequired(model.Options.Name!);
                report.MarkFailedRequired(model.Options.Name!, ex.Message);
                _logger.LogError(message + " Resolve the duplicates first - see docs/PHASE-2-DATABASE.md.");
            }
            else
            {
                report.MarkFailedOptional(model.Options.Name!, ex.Message);
                _logger.LogWarning(message);
            }
        }
        catch (Exception ex)
        {
            if (required)
            {
                report.MarkMissingRequired(model.Options.Name!);
                report.MarkFailedRequired(model.Options.Name!, ex.Message);
                _logger.LogError(ex, "The REQUIRED index '{IndexName}' could not be created.", model.Options.Name);
            }
            else
            {
                report.MarkFailedOptional(model.Options.Name!, ex.Message);
                _logger.LogWarning(ex, "The optional index '{IndexName}' could not be created.", model.Options.Name);
            }
        }
    }
}
