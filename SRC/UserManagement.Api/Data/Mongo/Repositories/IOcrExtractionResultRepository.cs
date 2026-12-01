using MongoDB.Driver;
using UserManagement.Api.Entities;

namespace UserManagement.Api.Data.Mongo.Repositories;

/// <summary>
/// Data-access contract for the <c>ocrExtractionResults</c> collection.
/// </summary>
public interface IOcrExtractionResultRepository
{
    /// <summary>Inserts a new scan record.</summary>
    Task InsertAsync(OcrExtractionResult result, IClientSessionHandle? session = null, CancellationToken cancellationToken = default);

    /// <summary>Updates an existing scan record.</summary>
    Task UpdateAsync(OcrExtractionResult result, IClientSessionHandle? session = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the scan with the given scan id when it belongs to the given user,
    /// otherwise null.
    /// </summary>
    Task<OcrExtractionResult?> GetByScanIdAsync(Guid scanId, Guid userId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the scans that are still "Completed" or "Failed" and whose expiry date
    /// has passed. Drives the cleanup job (BR-15).
    /// </summary>
    Task<IReadOnlyList<OcrExtractionResult>> GetExpiredAsync(DateTime nowUtc, CancellationToken cancellationToken = default);

    /// <summary>Deletes every scan record of the given user.</summary>
    Task DeleteByUserAsync(Guid userId, IClientSessionHandle? session = null, CancellationToken cancellationToken = default);

    /// <summary>Counts every scan record.</summary>
    Task<long> CountAsync(CancellationToken cancellationToken = default);
}