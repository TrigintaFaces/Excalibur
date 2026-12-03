// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


namespace Excalibur.Dispatch.Options.Delivery;

/// <summary>
/// Options that compose the outbox, inbox, and deduplication primitives into a single turnkey exactly-once
/// messaging registration (<c>AddExactlyOnceMessaging</c>), with a documented delivery-guarantee boundary.
/// </summary>
/// <remarks>
/// <para>
/// <b>Guarantee boundary.</b> The delivery guarantee depends on the registered inbox store's capabilities:
/// </para>
/// <list type="bullet">
/// <item><description>
/// <b>Exactly-once</b> when the inbox store offers <see cref="IScopedTransactionalInboxStore"/>, the seam the
/// inbox middleware commits through (it processes the message and marks it processed inside a single
/// transaction, so a crash can neither drop nor double-apply the effect). This covers only effects enlisted in
/// that transaction: a write to another database or a call to another service is outside it.
/// </description></item>
/// <item><description>
/// <b>At-least-once with durable deduplication</b> otherwise: the atomic claim protocol
/// (<see cref="IClaimableInboxStore"/>) suppresses concurrent duplicates and the inbox store suppresses
/// redelivered ones for as long as it keeps the processed entry, but a crash between handler success and the
/// processed-mark redelivers — so handlers MUST be idempotent.
/// </description></item>
/// </list>
/// <para>
/// <b>How long a processed message is remembered is the inbox store's own setting, not one on this type.</b>
/// Deduplication holds only while that window is longer than the time over which the transport can redeliver
/// a message; a redelivery that arrives after the entry is gone runs the handler again.
/// </para>
/// <para>
/// Set <see cref="RequireTransactionalExactlyOnce"/> to fail fast at startup unless the inbox store can provide
/// the transactional guarantee, rather than silently running with the weaker (at-least-once) contract.
/// </para>
/// <para>
/// The flag does not add the inbox to the dispatch pipeline, and nothing is deduplicated without it. A host
/// that sets the flag and has not configured the pipeline with the inbox middleware is refused at startup.
/// </para>
/// </remarks>
public sealed class ExactlyOnceOptions
{
	/// <summary>
	/// Gets or sets a value indicating whether registration requires an inbox store that supports transactional
	/// exactly-once processing (<see cref="IScopedTransactionalInboxStore"/>). When <see langword="true"/>, startup
	/// fails fast if the registered store cannot provide it; when <see langword="false"/> (the default), a
	/// non-transactional store is accepted under the documented at-least-once-with-deduplication boundary.
	/// </summary>
	/// <value><see langword="true"/> to enforce transactional exactly-once at startup; otherwise <see langword="false"/>.</value>
	public bool RequireTransactionalExactlyOnce { get; set; }
}
