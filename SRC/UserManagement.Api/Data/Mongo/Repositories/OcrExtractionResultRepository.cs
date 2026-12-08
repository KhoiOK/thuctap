using MongoDB.Driver;
using UserManagement.Api.Data.Mongo.Documents;
using UserManagement.Api.Entities;

namespace UserManagement.Api.Data.Mongo.Repositories;

/// <summary>
/// MongoDB implementation of <see cref="IOcrExtractionResultRepository"/>.
/// </summary>
public sealed class OcrExtractionResultRepository : IOcrExtractionResultRepository
{
    private readonly IMongoCollection<OcrExtractionResultDocument> _scans;

    public OcrExtractionResultRepository(IMongoDbContext context)
    {
        _scans = context.GetCollection<OcrExtractionResultDocument>();
    }

    public async Task InsertAsync(OcrExtractionResult result, IClientSessionHandle? session = null, CancellationToken cancellationToken = default)
    {
        var document = result.ToDocument();
        if (session is not null)
        {
            await _scans.InsertOneAsync(session, document, cancellationToken: cancellationToken);
            return;
        }

        await _scans.InsertOneAsync(document, cancellationToken: cancellationToken);
    }

    public async Task UpdateAsync(OcrExtractionResult result, IClientSessionHandle? session = null, CancellationToken cancellationToken = default)
    {
        var filter = Builders<OcrExtractionResultDocument>.Filter.Eq(o => o.Id, result.Id);

        var update = Builders<OcrExtractionResultDocument>.Update
            .Set(o => o.Status, (int)result.Status)
            .Set(o => o.DocumentId, result.DocumentId)
            .Set(o => o.ExpiresAt, result.ExpiresAt is null ? null : MongoMappings.ToUtc(result.ExpiresAt.Value))
            .Set(o => o.ErrorMessage, result.ErrorMessage)
            .Set(o => o.ProcessingTimeMs, result.ProcessingTimeMs)
            .Set(o => o.RawResult, result.RawResult)
            .Set(o => o.ExtractedFields, result.ExtractedFields)
            .Set(o => o.FrontImagePublicId, result.FrontImagePublicId)
            .Set(o => o.BackImagePublicId, result.BackImagePublicId);

        if (session is not null)
        {
            await _scans.UpdateOneAsync(session, filter, update, cancellationToken: cancellationToken);
            return;
        }

        await _scans.UpdateOneAsync(filter, update, cancellationToken: cancellationToken);
    }

    public async Task<OcrExtractionResult?> GetByScanIdAsync(Guid scanId, Guid userId, CancellationToken cancellationToken = default)
    {
        var filter = Builders<OcrExtractionResultDocument>.Filter.Eq(o => o.ScanId, scanId)
                     & Builders<OcrExtractionResultDocument>.Filter.Eq(o => o.UserId, userId);

        var document = await _scans.Find(filter).FirstOrDefaultAsync(cancellationToken);
        return document?.ToEntity();
    }

    public async Task<IReadOnlyList<OcrExtractionResult>> GetExpiredAsync(DateTime nowUtc, CancellationToken cancellationToken = default)
    {
        var filter = Builders<OcrExtractionResultDocument>.Filter.In(
                         o => o.Status,
                         new[] { (int)OcrScanStatus.Completed, (int)OcrScanStatus.Failed })
                     & Builders<OcrExtractionResultDocument>.Filter.Ne(o => o.ExpiresAt, null)
                     & Builders<OcrExtractionResultDocument>.Filter.Lt(o => o.ExpiresAt, MongoMappings.ToUtc(nowUtc));

        var documents = await _scans.Find(filter).ToListAsync(cancellationToken);
        return documents.Select(d => d.ToEntity()).ToList();
    }

    public async Task<IReadOnlyList<OcrExtractionResult>> GetByUserAsync(
        Guid userId, int limit = 50, CancellationToken cancellationToken = default)
    {
        // The index IX_OcrExtractionResults_UserId_CreatedAt serves this query
        // exactly: the filter on the user and the sort by the date, in that order.
        var filter = Builders<OcrExtractionResultDocument>.Filter.Eq(o => o.UserId, userId);

        // The projection is deliberate. The history is a list of events, and the
        // raw result + the extracted fields are exactly what it must NOT carry:
        // they are large, they hold personal data, and the history only needs to
        // say what happened to each attempt. It also keeps the read cheap -
        // the raw JSON of a scan can be tens of kilobytes.
        var projection = Builders<OcrExtractionResultDocument>.Projection.Expression(o => new OcrExtractionResultDocument
        {
            Id = o.Id,
            UserId = o.UserId,
            ScanId = o.ScanId,
            DocumentType = o.DocumentType,
            Status = o.Status,
            DocumentId = o.DocumentId,
            ProcessingTimeMs = o.ProcessingTimeMs,
            ErrorMessage = o.ErrorMessage,
            Outcome = o.Outcome,
            QualityLevel = o.QualityLevel,
            CreatedAt = o.CreatedAt,
            ExpiresAt = o.ExpiresAt
        });

        var documents = await _scans
            .Find(filter)
            .SortByDescending(o => o.CreatedAt)
            .Project(projection)
            .Limit(limit)
            .ToListAsync(cancellationToken);

        return documents.Select(d => d.ToEntity()).ToList();
    }

    public async Task DeleteByUserAsync(Guid userId, IClientSessionHandle? session = null, CancellationToken cancellationToken = default)
    {
        var filter = Builders<OcrExtractionResultDocument>.Filter.Eq(o => o.UserId, userId);

        if (session is not null)
        {
            await _scans.DeleteManyAsync(session, filter, new DeleteOptions(), cancellationToken);
            return;
        }

        await _scans.DeleteManyAsync(filter, cancellationToken);
    }

    public async Task<long> CountAsync(CancellationToken cancellationToken = default)
        => await _scans.CountDocumentsAsync(
            Builders<OcrExtractionResultDocument>.Filter.Empty,
            cancellationToken: cancellationToken);
}