// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Compliance;

/// <summary>
/// What an erasure established about one key handle it enumerated.
/// </summary>
/// <remarks>
/// <para>
/// <b>Every enumerated handle ends in exactly one of these, on the request's own record.</b> An erasure
/// enumerates a subject's handles and acts on each; without a recorded outcome per handle, a handle the
/// erasure looked at and could do nothing about leaves no trace, and the request can be reported complete
/// over it.
/// </para>
/// <para>
/// <b>Zero is deliberately not an outcome.</b> A default value reads as <see cref="NotDetermined"/>, which
/// no caller may treat as a statement about the handle.
/// </para>
/// </remarks>
public enum ErasureHandleDisposition
{
	/// <summary>Nothing decided this. Never recorded; reachable only from a default value.</summary>
	NotDetermined = 0,

	/// <summary>
	/// The handle's material is irrecoverable and every generation this erasure staged for it is on the
	/// destruction ledger. Terminal.
	/// </summary>
	Destroyed = 1,

	/// <summary>
	/// The key provider holds no live and no recoverable material at the handle, and no erasure of this
	/// subject staged a generation for it: there was nothing to destroy. Terminal, and not a failure.
	/// </summary>
	Absent = 2,

	/// <summary>
	/// The key provider has scheduled the handle's destruction and the material is still recoverable. NOT
	/// terminal: the request waits, and the confirmation pass resolves this to another value.
	/// </summary>
	AwaitingProviderDestruction = 3,

	/// <summary>
	/// The erasure cannot establish that the material it acted on is irrecoverable, and no later pass can
	/// either. Terminal. The request does not complete as a clean erasure while a handle carries this.
	/// </summary>
	/// <remarks>
	/// Two ways to arrive here, and the recorded detail says which. The handle's material was already
	/// deleted-but-recoverable when the erasure reached it, so its generation could not be read and no
	/// destruction record can ever be written for it. Or the handle was re-provisioned after its
	/// destruction was scheduled, and the key provider cannot answer for the earlier generation alone.
	/// </remarks>
	CannotBeConfirmed = 4,

	/// <summary>
	/// The destruction this erasure scheduled at the key provider was cancelled outside the framework: the
	/// generation it staged is live again. Terminal for THIS request, which ends partially completed.
	/// </summary>
	/// <remarks>
	/// The framework does not destroy the material again by itself, because somebody with access to the key
	/// provider decided it should be kept, and it does not wait for a destruction that is no longer
	/// scheduled. A new erasure request for the data subject is what destroys it.
	/// <para>
	/// Detected when the key provider's lookup returns a generation this erasure staged with a status
	/// other than <see cref="KeyStatus.PendingDestruction"/> or <see cref="KeyStatus.Destroyed"/>. A key
	/// provider must therefore never report material that is still scheduled for destruction as active.
	/// </para>
	/// </remarks>
	DestructionCancelled = 5,
}

/// <summary>
/// The recorded outcome for one key handle an erasure enumerated.
/// </summary>
/// <param name="KeyHandle">The key handle the outcome is about.</param>
/// <param name="Disposition">What the erasure established about the handle.</param>
/// <param name="Detail">
/// Why, in words an operator or an auditor can act on. Required in practice for
/// <see cref="ErasureHandleDisposition.CannotBeConfirmed"/>; <see langword="null"/> where the disposition
/// says everything there is to say.
/// </param>
public sealed record ErasureHandleOutcome(string KeyHandle, ErasureHandleDisposition Disposition, string? Detail)
{
	/// <summary>
	/// Gets a value indicating whether no later pass will change this outcome.
	/// </summary>
	/// <value>
	/// <see langword="true"/> for every disposition except
	/// <see cref="ErasureHandleDisposition.AwaitingProviderDestruction"/> and
	/// <see cref="ErasureHandleDisposition.NotDetermined"/>.
	/// </value>
	public bool IsTerminal => Disposition is ErasureHandleDisposition.Destroyed
		or ErasureHandleDisposition.Absent
		or ErasureHandleDisposition.CannotBeConfirmed
		or ErasureHandleDisposition.DestructionCancelled;
}
