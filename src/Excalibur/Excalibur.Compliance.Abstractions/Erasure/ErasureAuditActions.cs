// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


namespace Excalibur.Compliance;

/// <summary>
/// The audit action names an erasure verification reads back as evidence that a disposal was performed.
/// This framework writes three of the four; the fourth is read only.
/// </summary>
/// <remarks>
/// <para>
/// <b>These are a CONTRACT, not an implementation detail, and that is why they are public.</b> An erasure
/// verification establishes the audit-log half of its evidence by querying an audit
/// store for events carrying these actions. A consumer who routes audit events
/// through their own sink, filters them, applies a retention policy to them, or asserts on them in their
/// own tests needs to be able to name them. While these constants were private, the only way the
/// verification's audit check could ever have found a completion was for a consumer to guess strings they
/// had no way to read — so the check reported "no completion found" for every erasure this framework
/// executed, which is the opposite of the evidence a compliance programme is told it provides.
/// </para>
/// <para>
/// <b>The values are stable.</b> They are written into a consumer's durable audit log and read back by a
/// verification that may run much later, so changing one would orphan every event already recorded under
/// the old name. Treat them as a wire format: add a new action rather than rename an existing one.
/// </para>
/// <para>
/// An audit store is OPTIONAL. A deployment that registers none still performs erasures and still writes
/// the key-destruction ledger and the signed certificate; what it does not have is the audit-log half of
/// the evidence, and a verification correctly reports that half as unestablished rather than assuming it.
/// </para>
/// </remarks>
public static class ErasureAuditActions
{
	/// <summary>
	/// A key was destroyed as part of an erasure. One event per key handle.
	/// </summary>
	public const string KeyDeleted = "DataErasure.KeyDeleted";

	/// <summary>
	/// An erasure completed in full: every contributor succeeded, every key scheduled for destruction was
	/// destroyed, and every declared location was covered.
	/// </summary>
	public const string Completed = "DataErasure.Completed";

	/// <summary>
	/// An erasure did not complete. Written for a wholly failed request and for a partially completed one,
	/// because both leave the subject's erasure obligation undischarged and an auditor needs to see either.
	/// </summary>
	public const string Failed = "DataErasure.Failed";

	/// <summary>
	/// An erasure was rolled back. <b>This framework never writes this action</b>, and a verification
	/// treats it as a failure signal if it finds one.
	/// </summary>
	/// <remarks>
	/// <b>It is READ-ONLY on purpose, and it is not an unimplemented feature.</b> Erasure here is
	/// crypto-shredding: the key is destroyed at the key manager and cannot be brought back, so there is
	/// no rollback for this framework to perform and no status for one. The constant exists because a
	/// consumer may run their own compensating process -- a restore from a backup taken before the
	/// erasure, say -- and needs to be able to record it under a name the verification recognises. A
	/// verification that finds one stops treating the request as a clean disposal, which is the correct
	/// response to evidence that the data came back.
	/// </remarks>
	public const string RolledBack = "DataErasure.RolledBack";
}
