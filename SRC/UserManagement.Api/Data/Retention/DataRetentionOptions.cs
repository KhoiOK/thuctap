namespace UserManagement.Api.Data.Retention;

/// <summary>
/// Configuration of the data retention policy (F-07).
///
/// <para>
/// <b>Why this exists.</b> The system stores the images of the national ID cards
/// of real people. Under the principle of <i>purpose limitation</i> - and under
/// the Vietnamese data protection law that is built on it - such data must be
/// kept <b>only as long as the purpose requires</b>, and then erased. Without a
/// mechanism, the images stay on the CDN until somebody remembers to delete
/// them, and the legal obligation is an assumption rather than a fact.
/// </para>
///
/// <para>
/// <b>The crucial decision: the image is deleted, the metadata is kept.</b> The
/// organisation needs the <i>record</i> of a document - its type, its number,
/// its dates - long after it needs the <i>image</i> of it. Deleting both would
/// destroy the business data; keeping both forever would violate the law. The
/// split is the design, and it is why the option is about the <b>image</b> and
/// not about the document.
/// </para>
///
/// <para>
/// <b>The dry-run mode.</b> <see cref="PurgeEnabled"/> set to <c>false</c>
/// reports what <i>would</i> be deleted without deleting it. A purge that
/// cannot be previewed is a purge that an administrator will be afraid to
/// enable - and a purge that is never enabled is the same as no purge at all.
/// </para>
/// </summary>
public class DataRetentionOptions
{
    public const string SectionName = "DataRetention";

    /// <summary>
    /// How long the IMAGE of an identity document is kept, in days.
    /// The default is 2555 days (7 years) - the period after which a Vietnamese
    /// national ID card has expired and the organisation no longer has a
    /// business need for its scan.
    /// </summary>
    public int IdentityDocumentImageDays { get; set; } = 2555;

    /// <summary>
    /// How long the audit trail is kept, in days. The default is 2555 days.
    /// A value of 0 means the audit trail is never purged.
    /// </summary>
    public int AuditLogDays { get; set; } = 2555;

    /// <summary>
    /// How often the purge runs, in hours. The default is 24 hours.
    /// </summary>
    public int PurgeIntervalHours { get; set; } = 24;

    /// <summary>
    /// The switch of the automatic purge. When it is <c>false</c>, the purge job
    /// still runs, but it only REPORTS what it would do - it deletes nothing.
    /// The default is <c>true</c>: the legal obligation is met by default, and
    /// an operator who wants to preview has to switch it off explicitly.
    /// </summary>
    public bool PurgeEnabled { get; set; } = true;

    /// <summary>
    /// How many documents are processed per purge run. The purge works in
    /// batches so that a large backlog does not turn into one enormous
    /// transaction that holds the RAM and blocks the event loop.
    /// The default is 200.
    /// </summary>
    public int BatchSize { get; set; } = 200;

    /// <summary>
    /// The retention period of the images, as a <see cref="TimeSpan"/>.
    /// A non-positive value disables the image purge entirely - the images are
    /// then kept forever, which is the OLD behaviour, kept available for a
    /// deployment that has no legal obligation to erase.
    /// </summary>
    public TimeSpan ImageRetention => IdentityDocumentImageDays > 0
        ? TimeSpan.FromDays(IdentityDocumentImageDays)
        : TimeSpan.Zero;

    /// <summary>
    /// The retention period of the audit trail, as a <see cref="TimeSpan"/>.
    /// <see cref="TimeSpan.Zero"/> means the audit trail is never purged.
    /// </summary>
    public TimeSpan AuditLogRetention => AuditLogDays > 0
        ? TimeSpan.FromDays(AuditLogDays)
        : TimeSpan.Zero;

    /// <summary>
    /// How often the purge runs, as a <see cref="TimeSpan"/>.
    /// A non-positive value falls back to 24 hours.
    /// </summary>
    public TimeSpan PurgeInterval => PurgeIntervalHours > 0
        ? TimeSpan.FromHours(PurgeIntervalHours)
        : TimeSpan.FromHours(24);
}
