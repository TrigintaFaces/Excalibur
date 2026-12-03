// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;

namespace Excalibur.Compliance;

/// <summary>
/// A seal an erasure holds on one data subject: who holds it and at which epoch.
/// </summary>
/// <remarks>
/// Every write an erasure makes while sealed presents this value, and the store applies the write only while
/// the subject is still sealed by this claim at this epoch. An erasure whose seal another erasure took over
/// is refused by name and stops.
/// </remarks>
public sealed class ErasureSealGrant
{
	/// <summary>Initializes a new instance of the <see cref="ErasureSealGrant"/> class.</summary>
	/// <param name="owner">The owner the subject's key handles were derived from.</param>
	/// <param name="dataSubjectIdHash">The data subject's pseudonymisation token.</param>
	/// <param name="claimIdentity">The identity of the claim the holder has on its erasure request.</param>
	/// <param name="epoch">The subject's epoch as this seal set it.</param>
	public ErasureSealGrant(TenantId owner, string dataSubjectIdHash, string claimIdentity, long epoch)
	{
		Owner = owner ?? throw new ArgumentNullException(nameof(owner));
		ArgumentException.ThrowIfNullOrWhiteSpace(dataSubjectIdHash);
		ArgumentException.ThrowIfNullOrWhiteSpace(claimIdentity);
		DataSubjectIdHash = dataSubjectIdHash;
		ClaimIdentity = claimIdentity;
		Epoch = epoch;
	}

	/// <summary>Gets the owner the subject's key handles were derived from.</summary>
	/// <value>The resolved owner, never a storage partition.</value>
	public TenantId Owner { get; }

	/// <summary>Gets the data subject's pseudonymisation token.</summary>
	/// <value>The token an erasure request records for the subject.</value>
	public string DataSubjectIdHash { get; }

	/// <summary>Gets the identity of the claim the holder has on its erasure request.</summary>
	/// <value>The opaque identity the store minted when it granted the claim.</value>
	public string ClaimIdentity { get; }

	/// <summary>Gets the subject's epoch as this seal set it.</summary>
	/// <value>Every taking of the seal raises the epoch by one; a release leaves it where it is.</value>
	public long Epoch { get; }
}

/// <summary>
/// What a store decided about a request to seal a data subject.
/// </summary>
public enum ErasureSealOutcome
{
	/// <summary>Nothing decided this. Never returned by a conforming store.</summary>
	NotDetermined = 0,

	/// <summary>The subject is sealed by the caller and its epoch was raised by one.</summary>
	Granted = 1,

	/// <summary>
	/// Another erasure holds the seal and its lease has not lapsed by the store's clock. Nothing changed.
	/// </summary>
	HeldByAnother = 2,

	/// <summary>
	/// The erasure request does not carry the caller's claim, so the caller may not seal on its behalf.
	/// Nothing changed.
	/// </summary>
	ClaimLost = 3,
}

/// <summary>
/// The answer to a request to seal a data subject.
/// </summary>
public sealed class ErasureSealResult
{
	/// <summary>Initializes a new instance of the <see cref="ErasureSealResult"/> class.</summary>
	/// <param name="outcome">What the store decided.</param>
	/// <param name="grant">The seal, when the outcome is <see cref="ErasureSealOutcome.Granted"/>.</param>
	/// <param name="heldByRequestId">The erasure request holding the seal, when another holds it.</param>
	public ErasureSealResult(ErasureSealOutcome outcome, ErasureSealGrant? grant, Guid? heldByRequestId)
	{
		Outcome = outcome;
		Grant = grant;
		HeldByRequestId = heldByRequestId;
	}

	/// <summary>Gets what the store decided.</summary>
	/// <value>Never <see cref="ErasureSealOutcome.NotDetermined"/> from a conforming store.</value>
	public ErasureSealOutcome Outcome { get; }

	/// <summary>Gets the seal.</summary>
	/// <value>Non-null exactly when <see cref="Outcome"/> is <see cref="ErasureSealOutcome.Granted"/>.</value>
	public ErasureSealGrant? Grant { get; }

	/// <summary>Gets the erasure request holding the seal.</summary>
	/// <value>
	/// Set when <see cref="Outcome"/> is <see cref="ErasureSealOutcome.HeldByAnother"/> and the store could
	/// name the holder; otherwise <see langword="null"/>.
	/// </value>
	public Guid? HeldByRequestId { get; }
}
