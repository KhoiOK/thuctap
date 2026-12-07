using MongoDB.Driver;
using UserManagement.Api.Entities;

namespace UserManagement.Api.Data.Mongo.Repositories;

/// <summary>
/// Data-access contract for the <c>identityDocuments</c> collection.
/// </summary>
public interface IIdentityDocumentRepository
{
    /// <summary>Returns the documents of a user, ordered by document type.</summary>
    Task<IReadOnlyList<IdentityDocument>> ListByUserAsync(Guid userId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the document when it exists AND belongs to the given user, otherwise null.
    /// </summary>
    Task<IdentityDocument?> GetByIdAsync(Guid documentId, Guid userId, CancellationToken cancellationToken = default);

    /// <summary>Returns true when the user already has a document of that type.</summary>
    Task<bool> ExistsForTypeAsync(Guid userId, DocumentType documentType, Guid? excludeDocumentId = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns true when the (type, number) pair is already registered by another document.
    /// </summary>
    Task<bool> ExistsForNumberAsync(DocumentType documentType, string documentNumber, Guid? excludeDocumentId = null, CancellationToken cancellationToken = default);

    /// <summary>Inserts a new document.</summary>
    Task InsertAsync(IdentityDocument document, IClientSessionHandle? session = null, CancellationToken cancellationToken = default);

    /// <summary>Replaces the mutable fields of an existing document.</summary>
    Task UpdateAsync(IdentityDocument document, IClientSessionHandle? session = null, CancellationToken cancellationToken = default);

    /// <summary>Deletes a document that belongs to the given user.</summary>
    Task<bool> DeleteAsync(Guid documentId, Guid userId, IClientSessionHandle? session = null, CancellationToken cancellationToken = default);

    /// <summary>Deletes every document of the given user.</summary>
    Task DeleteByUserAsync(Guid userId, IClientSessionHandle? session = null, CancellationToken cancellationToken = default);

    /// <summary>Counts the documents of a user.</summary>
    Task<long> CountByUserAsync(Guid userId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Counts the documents of several users at once. Used by the user list, which needs
    /// the document count of every row of the current page without issuing one query per
    /// row (the EF Core version did it with a single JOIN + GROUP BY).
    /// </summary>
    Task<IReadOnlyDictionary<Guid, long>> CountByUsersAsync(
        IReadOnlyCollection<Guid> userIds,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists the documents of the users that are NOT soft-deleted, page by page.
    /// Used by the file reconciliation (Phase 6) to find the assets that are on the
    /// CDN but not referenced by any live record any more.
    /// </summary>
    /// <remarks>
    /// The soft-deleted users are excluded on purpose: their assets are SUPPOSED to
    /// be gone, so an asset that belongs to a soft-deleted user is an orphan and not a
    /// false positive.
    /// </remarks>
    Task<IReadOnlyList<IdentityDocument>> ListLiveForReconciliationAsync(
        int page = 1,
        int pageSize = 100,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists the documents whose IMAGE is older than the retention period (F-07).
    ///
    /// <para>
    /// A document qualifies when it still holds at least one image (the front one is
    /// always present) AND that image is old enough. The age is measured from
    /// <c>CreatedAt</c> - the moment the card was registered - and not from the last
    /// update, because an administrative correction must not reset the retention
    /// clock and keep a card's image alive for ever.
    /// </para>
    ///
    /// <para>
    /// The documents of the soft-deleted users are EXCLUDED: their images are
    /// already being deleted by the soft-delete path, and the retention policy must
    /// not fight it.
    /// </para>
    /// </summary>
    /// <param name="olderThanUtc">
    /// The documents created before this instant are the candidates. The caller
    /// computes it from the configured retention period.
    /// </param>
    /// <param name="limit">The maximum number of documents to return.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task<IReadOnlyList<IdentityDocument>> ListImagesPastRetentionAsync(
        DateTime olderThanUtc,
        int limit,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Clears the image references of a document, keeping its metadata (F-07).
    ///
    /// <para>
    /// This is the operation that implements the crucial split of the retention
    /// policy: the IMAGE is deleted, the RECORD is kept. After this call the
    /// document still knows its type, its number and its dates - the business data -
    /// but it no longer points at any asset on the CDN.
    /// </para>
    ///
    /// <para>
    /// It is idempotent: clearing an already-cleared document changes nothing and
    /// reports <c>false</c>.
    /// </para>
    /// </summary>
    /// <returns><c>true</c> when the document was found and updated.</returns>
    Task<bool> ClearImagesAsync(
        Guid documentId,
        Guid userId,
        CancellationToken cancellationToken = default);
}