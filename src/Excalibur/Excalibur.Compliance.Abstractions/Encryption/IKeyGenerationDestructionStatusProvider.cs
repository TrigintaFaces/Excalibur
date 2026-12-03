// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Compliance;

/// <summary>
/// An optional capability for an <see cref="IKeyManagementProvider"/> that states whether its backend still
/// holds any recoverable copy of ONE GENERATION of a key handle's material.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="IKeyDestructionStatusProvider"/> answers about a handle, and a handle is a name: material
/// re-provisioned at the name after a destruction makes the handle answer "not destroyed" for ever, although
/// the generation an erasure destroyed is gone. An erasure that staged a generation needs the answer about
/// that generation, and this capability is the only member that gives it.
/// </para>
/// <para>
/// <b>A provider that cannot answer per generation does not implement this.</b> It is segregated for that
/// reason. An erasure waiting on a handle such a provider has re-provisioned records that the destruction
/// cannot be confirmed and stops waiting; it never infers the answer from the handle's new material.
/// </para>
/// </remarks>
public interface IKeyGenerationDestructionStatusProvider
{
	/// <summary>
	/// Determines whether the backend still holds any recoverable copy of any version of one generation of a
	/// key handle's material.
	/// </summary>
	/// <param name="keyId">The key identifier, in the form accepted by <see cref="IKeyManagementProvider.GetKeyAsync"/>.</param>
	/// <param name="keyGeneration">
	/// The generation asked about, as reported on <see cref="KeyMetadata.Generation"/> while it was live.
	/// </param>
	/// <param name="cancellationToken">A token to cancel the operation.</param>
	/// <returns>
	/// <see langword="true"/> only when the backend holds no live and no recoverable copy of ANY VERSION of
	/// that generation. <see langword="false"/> when any version of it is live, or deleted but recoverable.
	/// </returns>
	/// <remarks>
	/// <para>
	/// <b>The answer quantifies over versions.</b> A generation is one provisioning lineage and spans every
	/// version rotation produced within it. "The current version is gone" is not this answer: an older
	/// version of the same generation that can still be recovered makes it <see langword="false"/>.
	/// </para>
	/// <para>
	/// <b>Absence is never evidence of destruction.</b> <see langword="true"/> rests on a backend statement
	/// that no recoverable copy of the generation remains, never on a lookup that failed to produce an
	/// answer. An answer that cannot be obtained is thrown.
	/// </para>
	/// </remarks>
	Task<bool> IsGenerationDestroyedAsync(string keyId, string keyGeneration, CancellationToken cancellationToken);
}
