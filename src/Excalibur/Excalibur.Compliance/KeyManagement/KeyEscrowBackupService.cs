// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;
using System.Security.Cryptography;

using Excalibur.Compliance.Diagnostics;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Excalibur.Compliance.KeyManagement;

/// <summary>
/// Configuration options for key escrow backup operations.
/// </summary>
public sealed class KeyEscrowBackupOptions
{
	/// <summary>
	/// Gets or sets the number of custodian shares that must be combined to recover a key, used when
	/// <see cref="IKeyEscrowService.GenerateRecoveryTokensAsync"/> is called without a threshold.
	/// </summary>
	/// <value>
	/// 3 by default. Must be at least 2 and no greater than <see cref="TotalShares"/>.
	/// </value>
	/// <remarks>
	/// This is a default, not a minimum: a caller that passes an explicit threshold gets that threshold.
	/// It applies to <see cref="KeyEscrowBackupService"/> only; a durable escrow registered in its place
	/// carries its own defaults.
	/// </remarks>
	public int SplitThreshold { get; set; } = 3;

	/// <summary>
	/// Gets or sets the number of custodian shares generated, used when
	/// <see cref="IKeyEscrowService.GenerateRecoveryTokensAsync"/> is called without a custodian count.
	/// </summary>
	/// <value>
	/// 5 by default. Must be at least <see cref="SplitThreshold"/> and no greater than 255.
	/// </value>
	/// <remarks>
	/// It applies to <see cref="KeyEscrowBackupService"/> only; a durable escrow registered in its place
	/// carries its own defaults.
	/// </remarks>
	public int TotalShares { get; set; } = 5;

	/// <summary>
	/// Gets or sets a value indicating whether the host accepts the in-memory escrow, which loses every
	/// escrowed key when the process exits.
	/// </summary>
	/// <value>
	/// <see langword="false"/> by default: startup fails when <see cref="KeyEscrowBackupService"/> is the
	/// registered <see cref="IKeyEscrowService"/>. Set it only for development and test hosts; production
	/// hosts register a durable escrow such as <c>AddSqlServerKeyEscrow</c>.
	/// </value>
	public bool AllowVolatileEscrow { get; set; }
}

/// <summary>
/// In-memory implementation of <see cref="IKeyEscrowService"/> providing key escrow
/// and backup capabilities with Shamir's Secret Sharing inspired threshold recovery.
/// </summary>
/// <remarks>
/// <para>
/// This implementation stores escrowed keys in memory and is suitable for development
/// and testing. Production deployments should use a durable store-backed implementation.
/// </para>
/// </remarks>
public sealed partial class KeyEscrowBackupService : IKeyEscrowService
{
	// The logical master-key selector used when encrypting escrowed key material. Recovery reconstructs the
	// same context so DecryptAsync resolves the identical key.
	private const string EscrowMasterKeyId = "escrow-master-key";

	// The quorum used when the service is constructed without options.
	private static readonly KeyEscrowBackupOptions DefaultQuorum = new();

	private readonly ConcurrentDictionary<string, EscrowEntry> _escrowStore = new(StringComparer.OrdinalIgnoreCase);
	private readonly TimeProvider _timeProvider;
	private readonly IEncryptionProvider _encryptionProvider;
	private readonly ILogger<KeyEscrowBackupService> _logger;

	// Held unresolved on purpose. The start-up validator for these options resolves this service to see
	// which escrow is registered, so reading the options while this service is being constructed would
	// re-enter that validator from inside its own resolution.
	private readonly IOptions<KeyEscrowBackupOptions>? _options;

	/// <summary>
	/// Initializes a new instance of the <see cref="KeyEscrowBackupService"/> class.
	/// </summary>
	/// <param name="encryptionProvider">The encryption provider for encrypting escrowed keys.</param>
	/// <param name="logger">The logger.</param>
	/// <param name="timeProvider"> The clock used for expiry and time-window decisions. Defaults to <see cref="TimeProvider.System"/>. </param>
	/// <param name="options">
	/// The escrow options, which supply the quorum used when a caller names none. Defaults to 3 of 5.
	/// </param>
	public KeyEscrowBackupService(
		IEncryptionProvider encryptionProvider,
		ILogger<KeyEscrowBackupService> logger,
		TimeProvider? timeProvider = null,
		IOptions<KeyEscrowBackupOptions>? options = null)
	{
		_options = options;
		_timeProvider = timeProvider ?? TimeProvider.System;
		_encryptionProvider = encryptionProvider ?? throw new ArgumentNullException(nameof(encryptionProvider));
		_logger = logger ?? throw new ArgumentNullException(nameof(logger));
	}

	/// <inheritdoc />
	public async Task<EscrowReceipt> BackupKeyAsync(
		string keyId,
		ReadOnlyMemory<byte> keyMaterial,
		EscrowOptions? options,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(keyId);

		// Empty key material would otherwise "succeed" and hand back a receipt for a backup that holds no
		// key, leaving an operator believing a key is recoverable when nothing was ever escrowed.
		if (keyMaterial.IsEmpty)
		{
			throw new ArgumentException("Key material must not be empty.", nameof(keyMaterial));
		}

		// An escrow may not be silently replaced: overwriting drops the existing entry's custodian batch
		// wraps, destroying the quorum that gates recovery of the key already in escrow. Opt in explicitly.
		if (!(options?.AllowOverwrite ?? false) && _escrowStore.ContainsKey(keyId))
		{
			throw new KeyEscrowException($"An escrow already exists for key '{keyId}'.")
			{ KeyId = keyId, ErrorCode = KeyEscrowErrorCode.EscrowAlreadyExists };
		}

		// Transient plaintext copy of the key material required by the encryption
		// provider. Zeroed in the finally so the secret never outlives this call
		// (defense-in-depth), regardless of success or failure.
		byte[]? transientKeyMaterial = null;

		try
		{
			var context = new EncryptionContext { KeyId = EscrowMasterKeyId };
			transientKeyMaterial = keyMaterial.ToArray();
			var encrypted = await _encryptionProvider.EncryptAsync(
				transientKeyMaterial, context, cancellationToken).ConfigureAwait(false);

			var escrowId = Guid.NewGuid().ToString("N");
			var now = _timeProvider.GetUtcNow();

			var entry = new EscrowEntry
			{
				KeyId = keyId,
				EscrowId = escrowId,
				// Store the FULL encrypted envelope (Iv/AuthTag/Algorithm/master-key metadata), not just the
				// ciphertext — recovery must DECRYPT it and return the real key, never raw ciphertext.
				EncryptedKeyMaterial = encrypted,
				EscrowedAt = now,
				ExpiresAt = options?.ExpiresIn is not null ? now.Add(options.ExpiresIn.Value) : null,
				State = EscrowState.Active,
				// Per-batch quorum envelope wraps, populated (and the master-only copy sealed) on the first
				// GenerateRecoveryTokensAsync. Empty until then.
				BatchWraps = []
			};

			_escrowStore[keyId] = entry;

			var receipt = new EscrowReceipt
			{
				KeyId = keyId,
				EscrowId = escrowId,
				EscrowedAt = now,
				ExpiresAt = entry.ExpiresAt,
				KeyHash = Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(keyMaterial.Span)),
				Algorithm = EncryptionAlgorithm.Aes256Gcm,
				MasterKeyVersion = encrypted.KeyVersion
			};

			LogKeyEscrowBackupCompleted(keyId, escrowId);

			return receipt;
		}
		catch (Exception ex)
		{
			LogKeyEscrowOperationFailed(keyId, "backup", ex);
			throw new KeyEscrowException($"Failed to backup key '{keyId}'.", ex);
		}
		finally
		{
			if (transientKeyMaterial is not null)
			{
				CryptographicOperations.ZeroMemory(transientKeyMaterial);
			}
		}
	}

	/// <inheritdoc />
	public async Task<ReadOnlyMemory<byte>> RecoverKeyAsync(
		string keyId,
		RecoveryToken token,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(keyId);
		ArgumentNullException.ThrowIfNull(token);

		if (!_escrowStore.TryGetValue(keyId, out var entry))
		{
			throw new KeyEscrowException($"No escrow exists for key '{keyId}'.")
			{ KeyId = keyId, ErrorCode = KeyEscrowErrorCode.KeyNotFound };
		}

		if (entry.State != EscrowState.Active)
		{
			// Report revocation as revocation: collapsing it into EscrowExpired tells an operator the escrow
			// lapsed on its own when it was in fact deliberately revoked.
			var stateErrorCode = entry.State == EscrowState.Revoked
				? KeyEscrowErrorCode.EscrowRevoked
				: KeyEscrowErrorCode.EscrowExpired;

			throw new KeyEscrowException($"Escrow for key '{keyId}' is in state '{entry.State}' and cannot be recovered.")
			{ KeyId = keyId, EscrowId = entry.EscrowId, ErrorCode = stateErrorCode };
		}

		if (entry.ExpiresAt.HasValue && _timeProvider.GetUtcNow() > entry.ExpiresAt)
		{
			throw new KeyEscrowException($"Escrow for key '{keyId}' has expired.")
			{ KeyId = keyId, EscrowId = entry.EscrowId, ErrorCode = KeyEscrowErrorCode.EscrowExpired };
		}

		if (token.EscrowId != entry.EscrowId)
		{
			throw new KeyEscrowException($"Recovery token does not belong to the active escrow for key '{keyId}'.")
			{ KeyId = keyId, EscrowId = entry.EscrowId, ErrorCode = KeyEscrowErrorCode.InvalidToken };
		}

		// Fail-closed M-of-N quorum: reconstruct + verify against the SERVER-side commitment(s), and learn WHICH
		// batch the quorum matched (each batch splits a distinct secret). Any failure throws with ZERO material.
		var storedCommitments = entry.BatchWraps.Select(static w => w.SecretCommitment).ToList();
		var quorum = QuorumRecoverySeam.RecoverAndVerifyQuorumSecretForBatch(token, keyId, storedCommitments);

		try
		{
			// Select the batch wrap the reconstructed quorum matched. The DEK is bound under KEK = HKDF(S_batch);
			// the master key alone strips only the outer layer and can NEVER derive the KEK (closes the bypass).
			var wrap = entry.BatchWraps.FirstOrDefault(
					w => CryptographicOperations.FixedTimeEquals(w.SecretCommitment, quorum.MatchedCommitment))
				?? throw new KeyEscrowException($"No key wrap exists for the recovered batch of key '{keyId}'.")
				{ KeyId = keyId, EscrowId = entry.EscrowId, ErrorCode = KeyEscrowErrorCode.KeyNotFound };

			// Outer layer: master-decrypt the wrapped inner ciphertext.
			var context = new EncryptionContext { KeyId = EscrowMasterKeyId };
			var innerCiphertext = await _encryptionProvider
				.DecryptAsync(wrap.Outer, context, cancellationToken)
				.ConfigureAwait(false);

			// Inner layer: derive the batch KEK from the reconstructed quorum secret and AES-GCM-unwrap the DEK.
			// A wrong quorum or tampered wrap throws (tag mismatch) = fail closed, zero key material.
			var kek = QuorumRecoverySeam.DeriveKek(quorum.Secret, wrap.KekSalt, BuildKekInfo(keyId, wrap.BatchId));
			try
			{
				var decrypted = QuorumRecoverySeam.UnwrapDek(innerCiphertext, kek, wrap.InnerIv, wrap.InnerAuthTag);
				LogKeyEscrowRecoveryCompleted(keyId);
				return decrypted;
			}
			finally
			{
				CryptographicOperations.ZeroMemory(kek);
			}
		}
		finally
		{
			// Zero the quorum secret only AFTER KEK derivation (moved from the former immediate Level-1 zero).
			CryptographicOperations.ZeroMemory(quorum.Secret);
		}
	}

	/// <inheritdoc />
	public async Task<RecoveryToken[]> GenerateRecoveryTokensAsync(
		string keyId,
		int? custodianCount,
		int? threshold,
		TimeSpan? expiresIn,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(keyId);

		// Each value resolves on its own and the PAIR is then checked, so an explicit count that cannot
		// hold the configured threshold is refused rather than quietly lowering the threshold to fit.
		var configured = _options?.Value ?? DefaultQuorum;
		var shares = custodianCount ?? configured.TotalShares;
		var required = threshold ?? configured.SplitThreshold;
		QuorumRecoverySeam.ValidateQuorum(shares, required);

		if (!_escrowStore.TryGetValue(keyId, out var entry))
		{
			throw new KeyEscrowException($"No escrow exists for key '{keyId}'.")
			{ KeyId = keyId, ErrorCode = KeyEscrowErrorCode.KeyNotFound };
		}

		// Fail closed if already sealed (a batch exists): adding a custodian batch requires an existing quorum's
		// consent (rotation), not supported on this path (PdM Option-A — no lone-holder-adds-a-bypass-batch).
		if (entry.EncryptedKeyMaterial is null || entry.BatchWraps.Count > 0)
		{
			throw AlreadySealed(keyId, entry.EscrowId);
		}

		var expiration = expiresIn ?? TimeSpan.FromHours(24);
		var now = _timeProvider.GetUtcNow();
		var batchId = Guid.NewGuid().ToString("N");

		// Fresh quorum secret S for THIS batch; ownership transfers here (zeroed after wrapping).
		var quorum = QuorumRecoverySeam.GenerateQuorumSharesWithSecret(shares, required);
		var batchWrap = await WrapKeyForBatchAsync(keyId, batchId, entry.EncryptedKeyMaterial, quorum, cancellationToken)
			.ConfigureAwait(false);

		// SEAL atomically: drop the master-only copy and record the batch wrap. If a concurrent caller sealed
		// first (BatchWraps non-empty / EncryptedKeyMaterial null), refuse and fail closed — this batch's tokens
		// were never recorded, so they must not be handed out.
		var didSeal = false;
		_ = _escrowStore.AddOrUpdate(
			keyId,
			_ => throw new KeyEscrowException($"No escrow exists for key '{keyId}'.")
			{ KeyId = keyId, ErrorCode = KeyEscrowErrorCode.KeyNotFound },
			(_, current) =>
			{
				if (current.EncryptedKeyMaterial is null || current.BatchWraps.Count > 0)
				{
					return current;
				}

				didSeal = true;
				return current with { EncryptedKeyMaterial = null, BatchWraps = [batchWrap] };
			});

		if (!didSeal)
		{
			throw AlreadySealed(keyId, entry.EscrowId);
		}

		var tokens = new RecoveryToken[shares];
		for (var i = 0; i < shares; i++)
		{
			tokens[i] = new RecoveryToken
			{
				TokenId = Guid.NewGuid().ToString("N"),
				KeyId = keyId,
				EscrowId = entry.EscrowId,
				ShareIndex = i + 1,
				// Genuine Shamir share (index encoded in the share header). Recoverable only when a threshold
				// of these are combined via RecoveryToken.Combine and verified against the stored commitment.
				ShareData = quorum.Shares[i],
				CreatedAt = now,
				ExpiresAt = now.Add(expiration),
				Threshold = required,
				TotalShares = shares
			};
		}

		return tokens;
	}

	// The HKDF context/label binding the batch KEK to this key and batch — identical at wrap and unwrap.
	private static string BuildKekInfo(string keyId, string batchId) =>
		$"excalibur:key-escrow:kek:v2|{keyId}|batch:{batchId}";

	private static KeyEscrowException AlreadySealed(string keyId, string escrowId) =>
		new($"Recovery tokens have already been generated for key '{keyId}'. Adding another custodian batch " +
			"requires an existing quorum's consent (rotation), which is not supported on this path.")
		{ KeyId = keyId, EscrowId = escrowId, ErrorCode = KeyEscrowErrorCode.EscrowExpired };

	/// <summary>
	/// Master-decrypts the DEK (the only point it is plaintext), binds it to this batch's quorum KEK
	/// (<c>inner = AES-GCM(DEK, HKDF(S))</c>) then master-encrypts the outer layer, and returns the batch wrap.
	/// The quorum secret and the plaintext DEK are zeroed before returning.
	/// </summary>
	private async Task<BatchWrap> WrapKeyForBatchAsync(
		string keyId,
		string batchId,
		EncryptedData masterEncryptedDek,
		QuorumEnvelopeGenerationResult quorum,
		CancellationToken cancellationToken)
	{
		var masterContext = new EncryptionContext { KeyId = EscrowMasterKeyId };
		var dek = await _encryptionProvider.DecryptAsync(masterEncryptedDek, masterContext, cancellationToken)
			.ConfigureAwait(false);
		try
		{
			var kekSalt = RandomNumberGenerator.GetBytes(32);
			var kek = QuorumRecoverySeam.DeriveKek(quorum.Secret, kekSalt, BuildKekInfo(keyId, batchId));
			QuorumKeyWrap innerWrap;
			try
			{
				innerWrap = QuorumRecoverySeam.WrapDek(dek, kek);
			}
			finally
			{
				CryptographicOperations.ZeroMemory(kek);
			}

			var outer = await _encryptionProvider.EncryptAsync(innerWrap.WrappedDek, masterContext, cancellationToken)
				.ConfigureAwait(false);

			return new BatchWrap(batchId, quorum.SecretCommitment, kekSalt, innerWrap.Iv, innerWrap.Tag, outer);
		}
		finally
		{
			CryptographicOperations.ZeroMemory(dek);
			CryptographicOperations.ZeroMemory(quorum.Secret);
		}
	}

	/// <inheritdoc />
	public Task<bool> RevokeEscrowAsync(
		string keyId,
		string? reason,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(keyId);

		if (!_escrowStore.TryGetValue(keyId, out var entry))
		{
			return Task.FromResult(false);
		}

		var revoked = entry with { State = EscrowState.Revoked };
		_escrowStore[keyId] = revoked;

		return Task.FromResult(true);
	}

	/// <inheritdoc />
	public Task<EscrowStatus?> GetEscrowStatusAsync(
		string keyId,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(keyId);

		if (!_escrowStore.TryGetValue(keyId, out var entry))
		{
			return Task.FromResult<EscrowStatus?>(null);
		}

		var status = new EscrowStatus
		{
			KeyId = entry.KeyId,
			EscrowId = entry.EscrowId,
			State = entry.State,
			EscrowedAt = entry.EscrowedAt,
			ExpiresAt = entry.ExpiresAt
		};

		return Task.FromResult<EscrowStatus?>(status);
	}

	[LoggerMessage(
		ComplianceEventId.KeyEscrowBackupCompleted,
		LogLevel.Information,
		"Key escrow backup completed for key {KeyId}, escrow {EscrowId}")]
	private partial void LogKeyEscrowBackupCompleted(string keyId, string escrowId);

	[LoggerMessage(
		ComplianceEventId.KeyEscrowRecoveryCompleted,
		LogLevel.Information,
		"Key escrow recovery completed for key {KeyId}")]
	private partial void LogKeyEscrowRecoveryCompleted(string keyId);

	[LoggerMessage(
		ComplianceEventId.KeyEscrowOperationFailed,
		LogLevel.Error,
		"Key escrow {Operation} failed for key {KeyId}")]
	private partial void LogKeyEscrowOperationFailed(string keyId, string operation, Exception exception);

	private sealed record EscrowEntry
	{
		public required string KeyId { get; init; }
		public required string EscrowId { get; init; }

		/// <summary>The master-only encrypted DEK, present only BEFORE any recovery tokens are generated. Once a
		/// token batch is generated the escrow is SEALED (this becomes <see langword="null"/>) and the key is
		/// recoverable only via the per-batch quorum envelope in <see cref="BatchWraps"/> — the master key alone
		/// can no longer unwrap it (closes the lone-holder bypass).</summary>
		public EncryptedData? EncryptedKeyMaterial { get; init; }

		public required DateTimeOffset EscrowedAt { get; init; }
		public DateTimeOffset? ExpiresAt { get; init; }
		public required EscrowState State { get; init; }

		/// <summary>The per-batch key wraps (multi-recipient envelope): for each token batch, the DEK bound under
		/// <c>KEK = HKDF(S_batch)</c>. Recovery selects the wrap whose server commitment the reconstructed quorum
		/// matched. Empty until the first batch is generated.</summary>
		public required IReadOnlyList<BatchWrap> BatchWraps { get; init; }
	}

	/// <summary>One token batch's key wrap: the escrowed DEK bound under a KEK derived from that batch's quorum
	/// secret (inner AES-GCM) and then master-encrypted (outer layer).</summary>
	private sealed record BatchWrap(
		string BatchId,
		byte[] SecretCommitment,
		byte[] KekSalt,
		byte[] InnerIv,
		byte[] InnerAuthTag,
		EncryptedData Outer);
}
