// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Compliance;

namespace Excalibur.Dispatch.Integration.Tests.Compliance;

/// <summary>
/// A key backend whose every transition is driven by the test, so an interleaving is CONSTRUCTED rather than
/// raced for.
/// </summary>
/// <remarks>
/// A handle is live, deleted-but-recoverable, or gone. The hooks run at the exact point the erasure executor
/// calls the backend, which is what lets an arm place a legal hold or take a claim over between two statements
/// of the executor without a sleep anywhere.
/// </remarks>
internal class ScriptedKeyBackend : IKeyManagementProvider, IKeyManagementAdmin
{
	private protected readonly Dictionary<string, (string Generation, bool Recoverable)> _material = new(StringComparer.Ordinal);

	// Generations whose handle has been given new material while they were still recoverable: a backend whose
	// names can be re-pointed keeps the old material restorable under its own identity.
	private readonly HashSet<string> _recoverableBehindAReusedName = new(StringComparer.Ordinal);

	/// <summary>Gets or sets whether a delete destroys at once or only schedules the destruction.</summary>
	public bool DestroysImmediately { get; set; } = true;

	/// <summary>Gets or sets whether deleting an already deleted-but-recoverable handle answers not-found.</summary>
	public bool ReportsRecoverableAsNotFoundOnDelete { get; set; }

	/// <summary>Gets or sets a hook run at the start of every generation read.</summary>
	public Func<string, Task>? OnRead { get; set; }

	/// <summary>Gets or sets a hook run at the start of every delete, before the material changes.</summary>
	public Func<string, Task>? OnDelete { get; set; }

	/// <summary>Gets or sets a hook run at the end of every delete, after the material has changed.</summary>
	public Func<string, Task>? OnDeleted { get; set; }

	/// <summary>Gets the handles a delete was issued for, in order.</summary>
	public List<string> Deletes { get; } = [];

	/// <summary>Provisions fresh live material at a handle and returns its generation.</summary>
	public string Provision(string handle)
	{
		if (_material.TryGetValue(handle, out var previous) && previous.Recoverable)
		{
			_ = _recoverableBehindAReusedName.Add(previous.Generation);
		}

		var generation = KeyGeneration.Mint().ToString();
		_material[handle] = (generation, Recoverable: false);
		return generation;
	}

	/// <summary>Puts a handle's live material into the deleted-but-recoverable state without an erasure.</summary>
	public void SoftDelete(string handle) => _material[handle] = (_material[handle].Generation, Recoverable: true);

	/// <summary>Cancels a scheduled destruction: the deleted-but-recoverable material is live again, unchanged.</summary>
	public void CancelDeletion(string handle) => _material[handle] = (_material[handle].Generation, Recoverable: false);

	/// <summary>Ends the recovery window: the deleted material is now irrecoverable.</summary>
	public void Purge(string handle)
	{
		if (_material.TryGetValue(handle, out var entry) && entry.Recoverable)
		{
			_ = _material.Remove(handle);
		}
	}

	/// <summary>Ends the recovery window of material whose name was re-used while it was still recoverable.</summary>
	public void PurgeBehindReusedNames() => _recoverableBehindAReusedName.Clear();

	/// <summary>Gets whether live material is at the handle.</summary>
	public bool IsLive(string handle) => _material.TryGetValue(handle, out var entry) && !entry.Recoverable;

	/// <summary>Gets whether any copy of the generation, live or recoverable, is still held.</summary>
	public bool Holds(string generation) =>
		_recoverableBehindAReusedName.Contains(generation)
		|| _material.Values.Any(entry => entry.Generation == generation);

	public async Task<KeyMetadata?> GetKeyAsync(string keyId, CancellationToken cancellationToken)
	{
		if (OnRead is { } hook)
		{
			await hook(keyId);
		}

		var answer = Describe(keyId);

		if (OnReadAnswered is { } answered)
		{
			await answered(keyId);
		}

		return answer;
	}

	/// <summary>Called after a read has been answered and before the answer is returned to the caller.</summary>
	public Func<string, Task>? OnReadAnswered { get; set; }

	/// <summary>Called after create-if-absent has decided its answer and before it returns.</summary>
	public Func<string, Task>? OnCreated { get; set; }

	private KeyMetadata? Describe(string keyId) =>
		_material.TryGetValue(keyId, out var entry) && !entry.Recoverable
			? new KeyMetadata
			{
				KeyId = keyId,
				Version = 1,
				Generation = KeyGeneration.Parse(entry.Generation),
				Status = KeyStatus.Active,
				Algorithm = EncryptionAlgorithm.Aes256Gcm,
				CreatedAt = DateTimeOffset.UtcNow,
			}
			: null;

	public async Task<KeyDestructionOutcome> DeleteKeyAsync(string keyId, int retentionDays, CancellationToken cancellationToken)
	{
		if (OnDelete is { } hook)
		{
			await hook(keyId);
		}

		Deletes.Add(keyId);
		var outcome = Delete(keyId);

		if (OnDeleted is { } after)
		{
			await after(keyId);
		}

		return outcome;
	}

	private KeyDestructionOutcome Delete(string keyId)
	{
		if (!_material.TryGetValue(keyId, out var entry))
		{
			return KeyDestructionOutcome.NotFound;
		}

		if (entry.Recoverable)
		{
			return ReportsRecoverableAsNotFoundOnDelete
				? KeyDestructionOutcome.NotFound
				: KeyDestructionOutcome.ScheduledAt(DateTimeOffset.UtcNow.AddDays(7));
		}

		if (DestroysImmediately)
		{
			_ = _material.Remove(keyId);
			return KeyDestructionOutcome.CompletedAt(DateTimeOffset.UtcNow);
		}

		_material[keyId] = (entry.Generation, Recoverable: true);
		return KeyDestructionOutcome.ScheduledAt(DateTimeOffset.UtcNow.AddDays(7));
	}

	public Task<KeyMetadata?> GetKeyVersionAsync(string keyId, int version, CancellationToken cancellationToken) =>
		GetKeyAsync(keyId, cancellationToken);

	public Task<KeyMetadata?> GetActiveKeyAsync(string? purpose, CancellationToken cancellationToken) =>
		Task.FromResult<KeyMetadata?>(null);

	public Task<KeyRotationResult> RotateKeyAsync(
		string keyId, EncryptionAlgorithm algorithm, string? purpose, DateTimeOffset? expiresAt, CancellationToken cancellationToken) =>
		throw new NotSupportedException();

	public async Task<KeyMetadata> CreateKeyIfAbsentAsync(
		string keyId, EncryptionAlgorithm algorithm, string? purpose, CancellationToken cancellationToken)
	{
		// Atomic, as a backend with a conditional create is: the material already there is returned as it is.
		if (!IsLive(keyId))
		{
			_ = Provision(keyId);
		}

		var created = Describe(keyId)!;

		if (OnCreated is { } hook)
		{
			await hook(keyId);
		}

		return created;
	}

	public Task<IReadOnlyList<KeyMetadata>> ListKeysAsync(KeyStatus? status, string? purpose, CancellationToken cancellationToken) =>
		Task.FromResult<IReadOnlyList<KeyMetadata>>([]);

	public Task<bool> SuspendKeyAsync(string keyId, string reason, CancellationToken cancellationToken) =>
		throw new NotSupportedException();

	public Task<bool> ReactivateKeyAsync(string keyId, CancellationToken cancellationToken) =>
		throw new NotSupportedException();
}


/// <summary>
/// The same backend, able to state whether a handle holds any recoverable copy. The base cannot, which is a
/// provider that destroys keys and can never confirm it afterwards.
/// </summary>
internal class ScriptedKeyStore : ScriptedKeyBackend, IKeyDestructionStatusProvider
{
	public Task<bool> IsKeyDestroyedAsync(string keyId, CancellationToken cancellationToken) =>
		Task.FromResult(!_material.ContainsKey(keyId));
}

/// <summary>
/// The same backend, able to answer for one generation of a handle rather than only for the handle.
/// </summary>
internal sealed class GenerationAwareScriptedKeyStore : ScriptedKeyStore, IKeyGenerationDestructionStatusProvider
{
	public Task<bool> IsGenerationDestroyedAsync(string keyId, string keyGeneration, CancellationToken cancellationToken) =>
		Task.FromResult(!Holds(keyGeneration));
}
/// <summary>
/// A backend that answers for a named generation and cannot answer for a handle: it can confirm what an erasure
/// staged, and cannot say whether some other handle of the subject holds material.
/// </summary>
internal sealed class GenerationOnlyScriptedKeyStore : ScriptedKeyBackend, IKeyGenerationDestructionStatusProvider
{
	public Task<bool> IsGenerationDestroyedAsync(string keyId, string keyGeneration, CancellationToken cancellationToken) =>
		Task.FromResult(!Holds(keyGeneration));
}
