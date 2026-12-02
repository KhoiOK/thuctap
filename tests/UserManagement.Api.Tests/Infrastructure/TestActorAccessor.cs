using UserManagement.Api.Data.Mongo.Repositories;

namespace UserManagement.Api.Tests.Infrastructure;

/// <summary>
/// An <see cref="ICurrentActorAccessor"/> that returns a fixed actor.
///
/// <para>
/// The audit trail needs to know WHO performed a write operation. The production
/// implementation reads the claims of the current HTTP request, which does not exist
/// in a test - so the tests inject this double and can then assert that the audit
/// entry names the right actor.
/// </para>
/// </summary>
public sealed class TestActorAccessor : ICurrentActorAccessor
{
    public Guid? Id { get; set; }

    public string? Role { get; set; } = "Admin";

    public string? CorrelationId { get; set; } = "test-correlation-id";

    /// <summary>An accessor that represents the system itself (a background job).</summary>
    public static TestActorAccessor System { get; } = new() { Id = null, Role = null, CorrelationId = null };
}
