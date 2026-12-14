// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


namespace Excalibur.Compliance;

/// <summary>
/// Configuration options for erasure processing.
/// </summary>
/// <remarks>
/// The default grace period is 72 hours to allow for:
/// - Cancellation of mistaken requests
/// - Legal hold integration
/// - Operational recovery
/// </remarks>
public sealed class ErasureOptions
{
	/// <summary>
	/// Gets or sets the default grace period before key deletion.
	/// Default: 72 hours.
	/// </summary>
	public TimeSpan DefaultGracePeriod { get; set; } = TimeSpan.FromHours(72);

	/// <summary>
	/// Gets or sets the minimum grace period (cannot be shorter).
	/// Default: 1 hour.
	/// </summary>
	public TimeSpan MinimumGracePeriod { get; set; } = TimeSpan.FromHours(1);

	/// <summary>
	/// Gets or sets the maximum grace period (cannot exceed GDPR deadline).
	/// Default: 30 days.
	/// </summary>
	public TimeSpan MaximumGracePeriod { get; set; } = TimeSpan.FromDays(30);

	/// <summary>
	/// Gets or sets how long a request may wait for the deployment's retention views to converge before
	/// it is recorded as awaiting that convergence rather than silently re-polled.
	/// </summary>
	/// <value>Seven days by default.</value>
	/// <remarks>
	/// <para>
	/// <b>Measured from when the erasure was REQUESTED, not from when an instance first noticed it was
	/// behind.</b> That is deliberate: a data subject's erasure deadline runs from their request, so this
	/// bound and the controller's legal obligation share one clock instead of inventing a second one. It
	/// also cannot be reset by a poll, because the request instant is written once at creation.
	/// </para>
	/// <para>
	/// <b>Two constraints bind the value, and the default satisfies both with margin.</b> It must
	/// comfortably exceed the longest plausible rolling deploy, because withholding DURING such a deploy
	/// is the correct behaviour and must not be cut short. And it must sit far inside the statutory
	/// response window, so that when it elapses a controller still has ample time to act. Erring long is
	/// the safer direction: while withheld the request stays visible to anyone listing pending erasures,
	/// so a long bound delays a report rather than losing anything, where a short one produces a
	/// premature one.
	/// </para>
	/// </remarks>
	public TimeSpan RetentionConvergenceWindow { get; set; } = TimeSpan.FromDays(7);


	/// <summary>
	/// Gets or sets whether FILING an erasure request consults the data inventory and reports what it
	/// found on the returned result. Default: true.
	/// </summary>
	/// <remarks>
	/// <para>
	/// This gates one step: the inventory lookup performed when a request is FILED, whose output is
	/// <c>ErasureResult.InventorySummary</c>. Turning it off means filing reports no summary, so a caller
	/// learns nothing at that point about which locations hold the subject's data.
	/// </para>
	/// <para>
	/// <b>It does NOT stop an erasure consulting the inventory.</b> Executing an erasure reads the
	/// inventory independently of this option — to resolve which per-subject keys to destroy, and to
	/// derive the locations and exemptions a certificate records. Those are not optional: suppressing them
	/// would make an erasure destroy fewer keys and certify coverage it had not established. So this
	/// option controls a REPORT, not whether the inventory participates in erasure.
	/// </para>
	/// <para>
	/// It also does not make locations discoverable: the inventory reports the locations a consumer has
	/// REGISTERED, and a store that was never registered is invisible to it whatever this is set to.
	/// </para>
	/// <para>
	/// <b>The name says LOOKUP rather than DISCOVERY deliberately.</b> Nothing in this framework scans for
	/// stores or synthesises locations from <c>[PersonalData]</c> annotations, so a name promising
	/// discovery described a capability the implementation does not have — and a consumer reading it in a
	/// GDPR erasure path would reasonably believe it was the thing that finds their personal data.
	/// </para>
	/// </remarks>
	public bool EnableDataInventoryLookup { get; set; } = true;

	/// <summary>
	/// Gets or sets a value indicating whether GDPR erasure is accepted as complete on the basis of
	/// per-subject key destruction (crypto-shred) alone, without a data-inventory discovery source
	/// verifying store-level coverage.
	/// </summary>
	/// <remarks>
	/// A completion certificate is relied on as a compliance record, so it fails closed: when this is
	/// <see langword="false"/> (the default) and no data-inventory discovery source is registered, the
	/// erasure registration is rejected at startup, because a certificate must never be issued over
	/// coverage that was never verified. Set this to <see langword="true"/> to explicitly accept
	/// key-destruction-only erasure — the per-subject key is still shredded, and certificates report a
	/// coverage basis of key destruction rather than store-verified coverage. Default: <see langword="false"/>.
	/// </remarks>
	public bool KeyShredOnlyErasure { get; set; }

	/// <summary>
	/// Gets or sets the verification methods to use.
	/// Default: AuditLog | KeyManagementSystem.
	/// </summary>
	public VerificationMethod VerificationMethods { get; set; } =
		VerificationMethod.AuditLog | VerificationMethod.KeyManagementSystem;

	/// <summary>
	/// Gets or sets retention-related options (certificate retention, signing keys).
	/// </summary>
	public ErasureRetentionOptions Retention { get; set; } = new();

	/// <summary>
	/// Gets or sets execution-related options (batch size, retry policy).
	/// </summary>
	public ErasureExecutionOptions Execution { get; set; } = new();

}

/// <summary>
/// Retention-related options for erasure processing.
/// </summary>
public sealed class ErasureRetentionOptions
{
	/// <summary>
	/// Gets or sets the retention period for erasure certificates.
	/// Default: 7 years (regulatory requirement).
	/// </summary>
	public TimeSpan CertificateRetentionPeriod { get; set; } = TimeSpan.FromDays(365 * 7);

	/// <summary>
	/// Gets or sets the HMAC-SHA256 signing key for certificate signatures.
	/// Must be at least 32 bytes for security. Configure from KMS/HSM in production.
	/// </summary>
	/// <remarks>
	/// Previously configured via <c>ErasureSigningOptions</c>; consolidated here
	/// to reduce constructor parameter count and co-locate signing configuration.
	/// </remarks>
	public byte[] SigningKey { get; set; } = [];
}

/// <summary>
/// Execution-related options for erasure processing (batch size, retry policy).
/// </summary>
public sealed class ErasureExecutionOptions
{
	/// <summary>
	/// Gets or sets the batch size for erasure operations.
	/// Default: 100 keys per batch.
	/// </summary>
	public int BatchSize { get; set; } = 100;

	/// <summary>
	/// Gets or sets the maximum retry attempts for failed erasures.
	/// Default: 3.
	/// </summary>
	public int MaxRetryAttempts { get; set; } = 3;

	/// <summary>
	/// Gets or sets the delay between retry attempts.
	/// Default: 30 seconds.
	/// </summary>
	public TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(30);

	/// <summary>
	/// Gets or sets how long an executing instance holds custody of an erasure request before another
	/// instance may take it over. Default: 15 minutes.
	/// </summary>
	/// <value>The claim duration. Must be greater than <see cref="TimeSpan.Zero"/>.</value>
	/// <remarks>
	/// <para>
	/// <b>This is the bound on how long an interrupted erasure stays invisible.</b> Taking a request for
	/// execution records who holds it and until when. If the holder dies, nothing re-offers the request
	/// until this elapses -- so the value is the worst-case delay before a subject's erasure resumes, and
	/// it was previously unbounded: an interrupted erasure stayed in the executing status forever, every
	/// query that looked for work correctly excluded it, and no operator had a row to look at.
	/// </para>
	/// <para>
	/// <b>Set it comfortably longer than a real erasure takes. It is NOT a timeout on the work</b> — a
	/// holder whose run outlasts it still completes and still certifies, because a lapse does not revoke
	/// custody and only another instance actually taking the request does. What a short value risks is
	/// two instances doing the same erasure concurrently, which is safe because the destruction is
	/// idempotent and the attestation is fenced, but it is wasted work and it produces a superseded
	/// executor that stands down part-way.
	/// </para>
	/// <para>
	/// <b>A lease-derived execution deadline was built and removed, and the reason is worth keeping.</b>
	/// Cutting the work off at this value less a margin never stopped the holder — the per-key handler
	/// catches every exception and continues — while it could fire between a key's destruction and the
	/// ledger write that records it. The fence already makes a late write safe, so a slow holder is
	/// harmless; a stopped one is the state nothing can repair.
	/// </para>
	/// </remarks>
	public TimeSpan ClaimDuration { get; set; } = TimeSpan.FromMinutes(15);

}
