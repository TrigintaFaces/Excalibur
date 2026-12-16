// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


namespace Excalibur.Dispatch;

/// <summary>
/// An opaque ownership term identifying one holder of a lease on an inbox entry, returned by
/// <see cref="ILeasedInboxStore.TryAcquireLeaseAsync"/>,
/// <see cref="ILeasedInboxStore.TryAcquireRetryLeaseAsync"/> or
/// <see cref="ILeasedInboxStore.TryAcquireRecoveryLeaseAsync"/> and presented on ownership-fenced outcome writes.
/// </summary>
/// <remarks>
/// <para>
/// The value is <b>chosen and written by the store</b>, never computed by the caller, and is compared
/// only for equality inside the store's own atomic step. Callers MUST treat it as opaque: do not parse
/// it, order it, or derive meaning from it. A new acquisition must carry a different identity from a
/// previous acquisition of the same entry, including after deletion and recreation. An expiry alone
/// cannot provide that guarantee: distinct acquisitions can have the same deadline. Stores use a
/// fresh generation identity, such as a GUID or a non-reused sequence, separately from the deadline.
/// </para>
/// <para>
/// The term is what makes a lapsed holder harmless. A caller whose lease expired still holds the term
/// of the lease it lost; the holder that replaced it carries a different one, so the lapsed caller's
/// failure write matches no row and takes no effect. Successful completion remains monotone and is
/// intentionally not fenced by ownership. Status alone cannot express failure ownership: at the instant of the
/// bad write the entry is legitimately <see cref="InboxStatus.Processing"/> — its successor's — so a
/// status predicate protects the terminal <i>state</i> and not the <i>term</i>.
/// </para>
/// </remarks>
/// <param name="Value">The store-chosen term. Opaque to callers.</param>
public readonly record struct LeaseToken(string Value)
{
	/// <summary>Returns the opaque term. Provided for diagnostics only; never parse this.</summary>
	/// <returns>The store-chosen term value.</returns>
	public override string ToString() => Value;
}
