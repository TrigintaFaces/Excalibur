// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


namespace Excalibur.Compliance;

/// <summary>
/// Provides core key management operations including retrieval, rotation, and active key lookup.
/// </summary>
/// <remarks>
/// <para>
/// Key management is separated from encryption to support:
/// - Cloud KMS integration (AWS KMS, Azure Key Vault, Google Cloud KMS)
/// - HSM-backed key storage
/// - Automated key rotation policies
/// </para>
/// <para> Implementations must ensure key material is never exposed in logs or errors. </para>
/// <para>
/// Administrative operations (listing, deletion, suspension) are defined in <see cref="IKeyManagementAdmin"/>.
/// Implementations typically implement both interfaces.
/// </para>
/// <para>
/// Optional capabilities — including durability, discovered via <see cref="IDurableKeyProvider"/> —
/// are resolved through <see cref="IServiceProvider.GetService(Type)"/>, never by casting the provider.
/// A provider answers for the capabilities it supplies; decorators MUST forward <c>GetService</c> to the
/// wrapped provider.
/// </para>
/// </remarks>
public interface IKeyManagementProvider : IServiceProvider
{
	/// <summary>
	/// Resolves an optional key-management capability, or <see langword="null"/> when it is unavailable.
	/// </summary>
	/// <param name="serviceType"> The capability interface to resolve, for example <see cref="IDurableKeyProvider"/>. </param>
	/// <returns>
	/// An instance assignable to <paramref name="serviceType"/> when this provider supplies the capability;
	/// otherwise <see langword="null"/>.
	/// </returns>
	/// <remarks>
	/// The default implementation answers for any capability this instance itself implements. Leaf providers
	/// need not override it. Decorators MUST override it to defer unknown capabilities to the provider they
	/// wrap; a decorator that does not forward silently disables the capability beneath it.
	/// </remarks>
	/// <exception cref="ArgumentNullException"> Thrown when <paramref name="serviceType"/> is null. </exception>
	object? IServiceProvider.GetService(Type serviceType)
	{
		ArgumentNullException.ThrowIfNull(serviceType);

		return serviceType.IsInstanceOfType(this) ? this : null;
	}

	/// <summary>
	/// Retrieves metadata for a specific encryption key.
	/// </summary>
	/// <param name="keyId"> The unique identifier of the key. </param>
	/// <param name="cancellationToken"> A token to cancel the operation. </param>
	/// <returns> The key metadata, or null when the handle is not addressable by lookup. </returns>
	/// <remarks>
	/// <para>
	/// <strong>A null return asserts that the LOOKUP found nothing. It is NOT an assertion that no
	/// recoverable material exists.</strong> A backend with a recovery window may answer null for a handle
	/// it can still restore, and that is conformant: Azure Key Vault reports a soft-deleted key as not
	/// found for the whole retention window, and a scheduled-but-not-yet-irreversible deletion behaves the
	/// same way. Every implementation answers the same question here, and that question is addressability.
	/// </para>
	/// <para>
	/// <strong>Where the answer cannot be established, THROW; never return null for a question you could
	/// not ask.</strong> Null is an assertion about the world, not a way to report that the backend was
	/// unreachable, refused the read, or timed out. A caller that must not act on an unknown treats a
	/// thrown lookup as "unknown" and declines; it cannot distinguish that from "nothing here" if a
	/// failure is flattened into null.
	/// </para>
	/// <para>
	/// <strong>For recoverability, ask <see cref="IKeyDestructionStatusProvider"/>.</strong> It exists
	/// because this lookup cannot answer that question: on a soft-delete backend the answer lives in a
	/// separate deleted-keys collection this method never reads. A caller that infers "no recoverable
	/// material" from a null here has made the backend's own deletion semantics part of its correctness
	/// argument, and will be wrong on at least one shipped provider.
	/// </para>
	/// </remarks>
	/// <exception cref="ArgumentNullException"> Thrown when <paramref name="keyId" /> is null or empty. </exception>
	Task<KeyMetadata?> GetKeyAsync(string keyId, CancellationToken cancellationToken);

	/// <summary>
	/// Retrieves metadata for a specific version of an encryption key.
	/// </summary>
	/// <param name="keyId"> The unique identifier of the key. </param>
	/// <param name="version"> The number the wanted version reports as <see cref="KeyMetadata.Version"/>. </param>
	/// <param name="cancellationToken"> A token to cancel the operation. </param>
	/// <returns>
	/// The metadata of the one version reporting <paramref name="version"/>, whose
	/// <see cref="KeyMetadata.Version"/> equals it; or null when no version of the key reports that number.
	/// </returns>
	/// <remarks>
	/// A version number is an identity, not a position: the answer is about the version that reported the
	/// number and never about another. A key's versions report distinct numbers within one generation, or a
	/// lookup by the shared number throws: an implementation that cannot establish which version a number
	/// names throws rather than choosing one, and must never return a different version. Numbers are not promised to start at 1, to be consecutive or to be
	/// ordered, so callers pass a number a provider reported and do not compute one.
	/// </remarks>
	Task<KeyMetadata?> GetKeyVersionAsync(string keyId, int version, CancellationToken cancellationToken);

	/// <summary>
	/// Gets the currently active key for encryption operations.
	/// </summary>
	/// <param name="purpose"> Optional purpose to filter keys. </param>
	/// <param name="cancellationToken"> A token to cancel the operation. </param>
	/// <returns> The active key metadata, or null if no active key exists. </returns>
	Task<KeyMetadata?> GetActiveKeyAsync(
		string? purpose,
		CancellationToken cancellationToken);

	/// <summary>
	/// Creates a new encryption key or rotates an existing key to a new version.
	/// </summary>
	/// <param name="keyId"> The unique identifier for the key. If the key exists, creates a new version. </param>
	/// <param name="algorithm"> The encryption algorithm for this key. </param>
	/// <param name="purpose"> Optional purpose or scope for the key. </param>
	/// <param name="expiresAt"> Optional expiration date for the key. </param>
	/// <param name="cancellationToken"> A token to cancel the operation. </param>
	/// <returns>
	/// The result of the rotation/creation operation. After a successful rotation the new key reports a
	/// <see cref="KeyMetadata.Version"/> different from every earlier version of the key,
	/// <see cref="GetKeyAsync"/> returns that version, and the previous version still resolves through
	/// <see cref="GetKeyVersionAsync"/> under the number it reported before. The new number is not promised to
	/// be greater than the previous one.
	/// </returns>
	Task<KeyRotationResult> RotateKeyAsync(
		string keyId,
		EncryptionAlgorithm algorithm,
		string? purpose,
		DateTimeOffset? expiresAt,
		CancellationToken cancellationToken);

	/// <summary>
	/// Ensures a key exists at <paramref name="keyId"/>, creating one only if none is there, and returns its
	/// current metadata.
	/// </summary>
	/// <param name="keyId"> The unique identifier for the key. </param>
	/// <param name="algorithm"> The encryption algorithm to use if a key has to be created. </param>
	/// <param name="purpose"> Optional purpose or scope for a key that has to be created. </param>
	/// <param name="cancellationToken"> A token to cancel the operation. </param>
	/// <returns> The metadata of the key now at <paramref name="keyId"/>. Never <see langword="null"/>. </returns>
	/// <remarks>
	/// <para>
	/// <b>This is not a rotation and must never behave like one.</b> If a key already exists at
	/// <paramref name="keyId"/> when the call begins, it adds no version, changes no version's status, and
	/// alters no attribute of the key: it returns what <see cref="GetKeyAsync"/> returns for it. A caller that
	/// wanted a key to exist has no reason to retire the one that already does, and
	/// <see cref="RotateKeyAsync"/> is create-OR-rotate, so using it to mean "create" demotes a live key
	/// whenever two callers race.
	/// </para>
	/// <para>
	/// <b>Every provider.</b> Two calls that do not overlap never produce a second version: the later one
	/// returns what <see cref="GetKeyAsync"/> returns and changes nothing.
	/// </para>
	/// <para>
	/// Calls that overlap while the key is absent may each create a version. Every
	/// <see cref="KeyMetadata.Version"/> returned resolves through <see cref="GetKeyVersionAsync"/>,
	/// unambiguously, for the life of the key, and material wrapped under it still unwraps. Once every
	/// overlapping call has returned, a provider holding no cached metadata reports exactly one of those
	/// versions <see cref="KeyStatus.Active"/>, <see cref="GetKeyAsync"/> returns it, and each other returned
	/// version is <see cref="KeyStatus.DecryptOnly"/>: never absent, ambiguous or
	/// <see cref="KeyStatus.Suspended"/>. This is the one case in which a version's status changes without a
	/// call to <see cref="RotateKeyAsync"/>.
	/// </para>
	/// <para>
	/// The returned <see cref="KeyMetadata.Version"/> and <see cref="KeyMetadata.Status"/> describe the key at
	/// the moment of return and are not a lease on it. Encrypt under what <see cref="GetKeyAsync"/> returns at
	/// encryption time.
	/// </para>
	/// <para>
	/// Versions created by overlapping first provisionings may carry different generations. An erasure of the
	/// key must record every generation present among its versions.
	/// </para>
	/// <para>
	/// <b>Providers with an atomic create, additionally.</b> All overlapping calls return the same
	/// <see cref="KeyMetadata.Version"/> and the same <see cref="KeyMetadata.Generation"/>, so none is demoted
	/// and no second version exists. Which of the two a provider offers is the backend's to state: a store
	/// with a conditional insert offers this, and a store whose only create operation also adds a version
	/// cannot.
	/// </para>
	/// <para>
	/// <b>The returned metadata may differ from the arguments.</b> An existing key keeps the algorithm and
	/// purpose it was created with; a caller that requires a particular algorithm must check the result rather
	/// than assume the arguments were applied.
	/// </para>
	/// <para>
	/// <b>Failure is thrown, never returned, and the result is never <see langword="null"/>.</b> A caller
	/// cannot proceed without the value, so it cannot mistake a failed provisioning for a usable key handle --
	/// which a result object reporting success by property makes easy to do and easy to miss.
	/// </para>
	/// </remarks>
	/// <exception cref="ArgumentException"> Thrown when <paramref name="keyId"/> is null or empty. </exception>
	Task<KeyMetadata> CreateKeyIfAbsentAsync(
		string keyId,
		EncryptionAlgorithm algorithm,
		string? purpose,
		CancellationToken cancellationToken);
}

/// <summary>
/// Provides administrative key management operations including listing, deletion, and suspension.
/// </summary>
/// <remarks>
/// <para>
/// This interface separates administrative operations from core key management
/// (<see cref="IKeyManagementProvider"/>) following the Interface Segregation Principle.
/// Consumers that only need to retrieve or rotate keys should depend on
/// <see cref="IKeyManagementProvider"/> instead.
/// </para>
/// <para>
/// Administrative operations include:
/// - Key inventory and listing
/// - Key deletion (crypto-shredding for GDPR compliance)
/// - Key suspension for security incidents
/// </para>
/// </remarks>
public interface IKeyManagementAdmin
{
	/// <summary>
	/// Lists all keys matching the specified filter criteria.
	/// </summary>
	/// <param name="status"> Optional filter by key status. Null returns all statuses. </param>
	/// <param name="purpose"> Optional filter by key purpose. Null returns all purposes. </param>
	/// <param name="cancellationToken"> A token to cancel the operation. </param>
	/// <returns> A list of key metadata matching the criteria. </returns>
	Task<IReadOnlyList<KeyMetadata>> ListKeysAsync(
		KeyStatus? status,
		string? purpose,
		CancellationToken cancellationToken);

	/// <summary>
	/// Destroys a key, or schedules it for irreversible destruction, and reports which of the two occurred.
	/// </summary>
	/// <param name="keyId"> The unique identifier of the key to delete. </param>
	/// <param name="retentionDays">
	/// The requested number of days to retain the key before irreversible destruction. A value of <c>0</c> requests
	/// immediate destruction. Implementations MUST NOT silently substitute a longer window: where a backend imposes a
	/// mandatory minimum retention, the effective irreversibility instant MUST be surfaced through the returned
	/// <see cref="KeyDestructionOutcome.IrreversibleAt"/> rather than clamped in silence.
	/// </param>
	/// <param name="cancellationToken"> A token to cancel the operation. </param>
	/// <returns>
	/// A <see cref="KeyDestructionOutcome"/> whose <see cref="KeyDestructionOutcome.State"/> distinguishes a key that is
	/// irrecoverable on return (<see cref="KeyDestructionState.Completed"/>) from one merely scheduled and still recoverable
	/// until <see cref="KeyDestructionOutcome.IrreversibleAt"/> (<see cref="KeyDestructionState.ScheduledIrreversible"/>),
	/// or a key that did not exist (<see cref="KeyDestructionState.NotFound"/>, an idempotent no-op).
	/// </returns>
	/// <remarks>
	/// For GDPR Right to Erasure, crypto-shredding is achieved by destroying the encryption key, rendering all data
	/// encrypted with that key unrecoverable. Callers issuing a completion attestation MUST treat only
	/// <see cref="KeyDestructionState.Completed"/> as irrecoverable-now: a
	/// <see cref="KeyDestructionState.ScheduledIrreversible"/> key remains recoverable until its window elapses and MUST NOT
	/// be attested as erased. On failure of the underlying destruction primitive, implementations MUST fail closed (surface
	/// the failure), never report a false success.
	/// </remarks>
	Task<KeyDestructionOutcome> DeleteKeyAsync(
		string keyId,
		int retentionDays,
		CancellationToken cancellationToken);

	/// <summary>
	/// Suspends a key, preventing its use for any cryptographic operations.
	/// </summary>
	/// <param name="keyId"> The unique identifier of the key to suspend. </param>
	/// <param name="reason"> The reason for suspension (for audit purposes). </param>
	/// <param name="cancellationToken"> A token to cancel the operation. </param>
	/// <returns> True if the key was suspended; false if the key was not found. </returns>
	Task<bool> SuspendKeyAsync(
		string keyId,
		string reason,
		CancellationToken cancellationToken);

	/// <summary>
	/// Reactivates a previously suspended key, restoring its use for cryptographic operations.
	/// </summary>
	/// <param name="keyId"> The unique identifier of the key to reactivate. </param>
	/// <param name="cancellationToken"> A token to cancel the operation. </param>
	/// <returns> True if the key was reactivated; false if the key was not found. </returns>
	/// <remarks>
	/// This is the inverse of <see cref="SuspendKeyAsync"/>. A key that is not suspended is
	/// returned to (or left in) the active state.
	/// </remarks>
	Task<bool> ReactivateKeyAsync(
		string keyId,
		CancellationToken cancellationToken);
}

/// <summary>
/// Marks an <see cref="IKeyManagementProvider"/> whose key material is durable — keys survive a process
/// restart. A provider advertises this capability by answering for it from
/// <see cref="IServiceProvider.GetService(Type)"/>; consumers query rather than cast, so the capability
/// is discoverable through decorators.
/// </summary>
public interface IDurableKeyProvider
{
}
