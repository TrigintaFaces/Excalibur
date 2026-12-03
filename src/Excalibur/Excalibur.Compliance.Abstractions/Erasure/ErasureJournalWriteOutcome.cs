// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Compliance;

/// <summary>
/// What a write to an erasure request's key journal did: the staged intent, the destruction record, or the
/// per-handle outcome.
/// </summary>
/// <remarks>
/// <para>
/// <b>Two answers, because there are two.</b> A journal write either happened for the holder of the
/// request's claim, or the caller is no longer that holder. The status writes on <see cref="IErasureStore"/>
/// have two more answers, an illegal transition and an absent request, and neither can be returned here: a
/// journal write makes no transition, and an absent request is raised as
/// <see cref="KeyNotFoundException"/> by every journal member. Sharing the wider type let a caller treat
/// "anything but applied" as a lost claim, which read a value nobody defined as an ordinary takeover.
/// </para>
/// <para>
/// <b>Zero is deliberately not an outcome.</b> A default value, or one a test double never set, reads as
/// <see cref="NotDetermined"/>, which no caller may treat as either answer.
/// </para>
/// </remarks>
public enum ErasureJournalWriteOutcome
{
	/// <summary>Nothing decided this. Never returned by a conforming store.</summary>
	NotDetermined = 0,

	/// <summary>The caller holds the request's claim and the write is on the journal, including when it already was.</summary>
	Applied = 1,

	/// <summary>
	/// The request no longer carries the caller's claim: another claim superseded it, or a status write
	/// cleared it. The caller must stop before it calls the key provider again.
	/// </summary>
	/// <remarks>
	/// For the staged intent and the per-handle outcome nothing was written. For the destruction record the
	/// row IS written when this request staged that generation, because the caller may be the only holder of
	/// the key provider's answer; the caller is told to stop all the same.
	/// </remarks>
	ClaimLost = 2,

	/// <summary>
	/// The data subject is no longer sealed by the caller: another erasure took the seal over, or it was
	/// released. Nothing was staged, and the caller must stop before it calls the key provider again.
	/// </summary>
	/// <remarks>Returned only by a write that presented a seal.</remarks>
	SealLost = 3,
}
