using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using UserManagement.Api.Data.Mongo;
using UserManagement.Api.Data.Mongo.Documents;
using UserManagement.Api.Data.Mongo.Repositories;
using UserManagement.Api.Entities;

namespace UserManagement.Web.Tests.Infrastructure;

/// <summary>
/// Helpers for the Web test harnesses to seed and inspect the MongoDB database that
/// backs the API host. It replaces the direct <c>ApplicationDbContext</c> usage of the
/// EF Core version.
///
/// The helpers work on the raw collections (not on the repositories) so the tests can
/// assert on the STORED state - including the soft-deleted documents that the
/// repositories hide behind the active filter.
/// </summary>
public static class MongoTestData
{
    /// <summary>
    /// The connection string used by the test harnesses. It comes from the
    /// <c>MONGODB_TEST_URI</c> environment variable and falls back to the local
    /// default.
    /// </summary>
    public static string ConnectionString =>
        Environment.GetEnvironmentVariable("MONGODB_TEST_URI")
        ?? "mongodb://127.0.0.1:27017";

    /// <summary>Returns the typed collection of the given API service provider.</summary>
    public static IMongoCollection<TDocument> Collection<TDocument>(IServiceProvider services)
        => services.GetRequiredService<IMongoDbContext>().GetCollection<TDocument>();

    /// <summary>Returns the users collection of the given API service provider.</summary>
    public static IMongoCollection<UserDocument> Users(IServiceProvider services)
        => Collection<UserDocument>(services);

    /// <summary>Returns the identity documents collection of the given API service provider.</summary>
    public static IMongoCollection<IdentityDocumentDocument> Documents(IServiceProvider services)
        => Collection<IdentityDocumentDocument>(services);

    /// <summary>Returns the OCR scan collection of the given API service provider.</summary>
    public static IMongoCollection<OcrExtractionResultDocument> Scans(IServiceProvider services)
        => Collection<OcrExtractionResultDocument>(services);

    /// <summary>
    /// Inserts a user directly into the collection. The email is normalized to lower
    /// case exactly like <c>UserValidator</c> does, so the partial unique index
    /// behaves like it does in production.
    /// </summary>
    public static async Task<User> SeedUserAsync(
        IServiceProvider services,
        string fullName,
        string email,
        string phoneNumber,
        DateOnly? dateOfBirth = null,
        string? address = null)
    {
        var user = new User
        {
            Id = Guid.NewGuid(),
            FullName = fullName,
            FullNameSearch = User.BuildFullNameSearch(fullName),
            Email = email.Trim().ToLowerInvariant(),
            PhoneNumber = phoneNumber,
            DateOfBirth = dateOfBirth,
            Address = address,
            CreatedAt = DateTime.UtcNow
        };

        var repository = services.GetRequiredService<IUserRepository>();
        await repository.InsertAsync(user);

        return user;
    }

    /// <summary>
    /// Inserts an identity document directly into the collection.
    /// </summary>
    public static async Task<IdentityDocument> SeedDocumentAsync(
        IServiceProvider services,
        Guid userId,
        DocumentType documentType,
        string documentNumber,
        string? frontPublicId = null,
        string? backPublicId = null)
    {
        var document = new IdentityDocument
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            DocumentType = documentType,
            DocumentNumber = documentNumber,
            FrontImagePublicId = frontPublicId ?? string.Empty,
            BackImagePublicId = backPublicId,
            CreatedAt = DateTime.UtcNow
        };

        var repository = services.GetRequiredService<IIdentityDocumentRepository>();
        await repository.InsertAsync(document);

        return document;
    }

    /// <summary>
    /// Counts every document of the collection, including the soft-deleted ones.
    /// </summary>
    public static async Task<long> CountAllAsync(IServiceProvider services, CancellationToken cancellationToken = default)
        => await Users(services).CountDocumentsAsync(Builders<UserDocument>.Filter.Empty, cancellationToken: cancellationToken);

    /// <summary>
    /// Counts the users that are NOT soft-deleted (the documents the API can see).
    /// </summary>
    public static async Task<long> CountActiveAsync(IServiceProvider services, CancellationToken cancellationToken = default)
        => await Users(services).CountDocumentsAsync(
            Builders<UserDocument>.Filter.Eq(u => u.IsDeleted, false),
            cancellationToken: cancellationToken);

    /// <summary>Finds a user by e-mail, including the soft-deleted ones.</summary>
    public static async Task<UserDocument?> FindUserByEmailAsync(
        IServiceProvider services,
        string email,
        CancellationToken cancellationToken = default)
        => await Users(services).Find(u => u.Email == email.Trim().ToLowerInvariant())
                                .FirstOrDefaultAsync(cancellationToken);

    /// <summary>Finds a user by id, including the soft-deleted ones.</summary>
    public static async Task<UserDocument?> FindUserByIdAsync(
        IServiceProvider services,
        Guid id,
        CancellationToken cancellationToken = default)
        => await Users(services).Find(u => u.Id == id).FirstOrDefaultAsync(cancellationToken);

    /// <summary>Finds a user by full name, including the soft-deleted ones.</summary>
    public static async Task<UserDocument?> FindUserByFullNameAsync(
        IServiceProvider services,
        string fullName,
        CancellationToken cancellationToken = default)
        => await Users(services).Find(u => u.FullName == fullName).FirstOrDefaultAsync(cancellationToken);

    /// <summary>Counts the users with the given e-mail (soft-deleted ones included).</summary>
    public static Task<long> CountUsersByEmailAsync(
        IServiceProvider services,
        string email,
        CancellationToken cancellationToken = default)
        => Users(services).CountDocumentsAsync(
            Builders<UserDocument>.Filter.Eq(u => u.Email, email.Trim().ToLowerInvariant()),
            cancellationToken: cancellationToken);

    /// <summary>Finds the identity documents of a user.</summary>
    public static Task<List<IdentityDocumentDocument>> FindDocumentsByUserAsync(
        IServiceProvider services,
        Guid userId,
        CancellationToken cancellationToken = default)
        => Documents(services).Find(d => d.UserId == userId).ToListAsync(cancellationToken);

    /// <summary>Finds an identity document by its (type, number) pair.</summary>
    public static async Task<IdentityDocumentDocument?> FindDocumentByNumberAsync(
        IServiceProvider services,
        DocumentType documentType,
        string documentNumber,
        CancellationToken cancellationToken = default)
        => await Documents(services).Find(d => d.DocumentType == (int)documentType
                                              && d.DocumentNumber == documentNumber)
                                  .FirstOrDefaultAsync(cancellationToken);

    /// <summary>Finds an OCR scan record by its scan id.</summary>
    public static async Task<OcrExtractionResultDocument?> FindScanByScanIdAsync(
        IServiceProvider services,
        Guid scanId,
        CancellationToken cancellationToken = default)
        => await Scans(services).Find(o => o.ScanId == scanId).FirstOrDefaultAsync(cancellationToken);

    /// <summary>Counts every OCR scan record.</summary>
    public static Task<long> CountScansAsync(IServiceProvider services, CancellationToken cancellationToken = default)
        => Scans(services).CountDocumentsAsync(Builders<OcrExtractionResultDocument>.Filter.Empty, cancellationToken: cancellationToken);

    /// <summary>
    /// Drops the test database. Best effort - a leftover database must never fail the
    /// suite.
    /// </summary>
    public static async Task DropDatabaseAsync(string databaseName)
    {
        try
        {
            var client = new MongoClient(ConnectionString);
            await client.DropDatabaseAsync(databaseName);
        }
        catch
        {
            // Best effort cleanup.
        }
    }
}
