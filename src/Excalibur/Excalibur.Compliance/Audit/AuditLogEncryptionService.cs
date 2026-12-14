// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Buffers.Binary;
using System.Globalization;
using System.Text;

using Excalibur.Compliance.Diagnostics;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Excalibur.Compliance.Audit;

/// <summary>
/// Implementation of <see cref="IAuditLogEncryptor"/> that encrypts audit log entry
/// fields at rest using the existing key management infrastructure.
/// </summary>
public sealed partial class AuditLogEncryptionService : IAuditLogEncryptor
{
	/// <summary>
	/// AES-GCM nonce size in bytes (96-bit IV required by AES-GCM).
	/// </summary>
	private const int AesGcmIvSizeBytes = 12;

	/// <summary>
	/// AES-GCM authentication tag size in bytes (128-bit tag).
	/// </summary>
	private const int AesGcmAuthTagSizeBytes = 16;

	/// <summary>
	/// Size in bytes of the envelope format-version header: a single byte at offset 0.
	/// </summary>
	private const int FormatVersionHeaderSizeBytes = 1;

	/// <summary>
	/// The current envelope format version written to byte 0. Lets decryption reject an unknown or
	/// future envelope layout with a surfaced error instead of misparsing it. Bump only on a
	/// breaking envelope-layout change.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Version 3 added the wrapped data key. Versions 1 and 2 recorded the key by handle and version only,
	/// which is sufficient for a key service that exports raw key material and is <em>not</em> sufficient for
	/// one that only wraps: a cloud KMS or HSM deliberately never exports key bytes, so the data key has to
	/// travel with the ciphertext or it is gone. On such a deployment the write succeeded and every
	/// subsequent read threw, which is the worst available ordering — the moment the consumer could still
	/// have acted was silent, and by the time the system was loud the plaintext no longer existed.
	/// </para>
	/// <para>
	/// Version 2 added the key-generation field. Version 1 carried only the key version, which is an ordinal
	/// that restarts at 1 once key material is destroyed and re-minted, so a version-1 envelope cannot state
	/// which provisioning of the key encrypted it.
	/// </para>
	/// <para>
	/// An envelope written in any earlier version is refused by name rather than read. Each earlier layout
	/// lacks a field that is bound into the authentication tag of every envelope written since, so reading
	/// one as the current layout surfaces as a tag mismatch — which on an audit trail is indistinguishable
	/// from tampering, and calls for the opposite response.
	/// </para>
	/// </remarks>
	private const byte CurrentEnvelopeFormatVersion = 3;

	/// <summary>
	/// Size in bytes of the key-version header (a little-endian <see cref="int"/>), following the format-version byte.
	/// </summary>
	private const int KeyVersionHeaderSizeBytes = sizeof(int);

	/// <summary>
	/// Byte offset of the key-version header within the envelope (immediately after the format-version byte).
	/// </summary>
	private const int KeyVersionOffset = FormatVersionHeaderSizeBytes;

	/// <summary>
	/// Size in bytes of the key-generation length header: a single byte holding either zero or
	/// <see cref="KeyGenerationSizeBytes"/>.
	/// </summary>
	private const int KeyGenerationLengthHeaderSizeBytes = 1;

	/// <summary>
	/// Byte offset of the key-generation length header (after the format-version and key-version headers).
	/// </summary>
	private const int KeyGenerationLengthOffset = FormatVersionHeaderSizeBytes + KeyVersionHeaderSizeBytes;

	/// <summary>
	/// Byte offset of the key-generation characters (immediately after their length header).
	/// </summary>
	private const int KeyGenerationOffset = KeyGenerationLengthOffset + KeyGenerationLengthHeaderSizeBytes;

	/// <summary>
	/// Size in bytes of a key generation on the wire: the 32 hexadecimal characters a generation is, as ASCII.
	/// </summary>
	/// <remarks>
	/// A generation is fixed-width by construction, so the length header carries only zero or this value. Zero
	/// means the key provider named no generation for the key, which is recorded rather than invented: an
	/// all-zero field would be indistinguishable from a generation of 32 zero characters, which is well-formed.
	/// </remarks>
	private const int KeyGenerationSizeBytes = 32;

	/// <summary>
	/// Size in bytes of the wrapped-data-key blob length header (a little-endian <see cref="ushort"/>), which
	/// follows the key-generation characters and opens the wrapped-data-key region.
	/// </summary>
	/// <remarks>
	/// Two bytes rather than one: a wrapped data key is a key service's own ciphertext, and an RSA-4096 wrap
	/// is 512 bytes, so a single-byte length could not express it. Zero means the payload was encrypted under
	/// raw key material, carries no wrapped key, and the region ends here — recorded as a length of zero
	/// rather than by the field's absence, so the reader never has to infer which scheme wrote it.
	/// </remarks>
	private const int WrappedKeyBlobLengthHeaderSizeBytes = sizeof(ushort);

	/// <summary>
	/// Size in bytes of the wrapping-key-identity length header (a little-endian <see cref="ushort"/>),
	/// present only when the blob length is non-zero.
	/// </summary>
	/// <remarks>
	/// The identity is persisted because the unwrap resolves the exact key version that performed the wrap
	/// rather than whichever is current at read time, and because the provider contract branches on its
	/// presence. Zero length means the provider embeds the identity in the blob instead, which is the
	/// documented alternative and not an omission.
	/// </remarks>
	private const int WrappedKeyIdLengthHeaderSizeBytes = sizeof(ushort);

	/// <summary>
	/// Size in bytes of the wrapping-algorithm length header (a single byte), present only when the blob
	/// length is non-zero.
	/// </summary>
	private const int WrappedKeyAlgorithmLengthHeaderSizeBytes = 1;

	/// <summary>
	/// Largest wrapped data key blob this reader will accept, as a malformed-envelope bound.
	/// </summary>
	/// <remarks>
	/// A wrapped data key is a key service's ciphertext over a symmetric key: 512 bytes for an RSA-4096 wrap
	/// and well under that for every shipped provider. The bound exists so a corrupt length header is refused
	/// by name instead of slicing the ciphertext at an arbitrary offset, which would surface as an
	/// authentication-tag mismatch — and on an audit trail that reads as tampering, which calls for the
	/// opposite response.
	/// </remarks>
	private const int MaxWrappedKeyBlobSizeBytes = 1024;

	/// <summary>
	/// Largest wrapping-key identity this reader will accept, as a malformed-envelope bound. A provider-side
	/// key identity is a URI or ARN; this is generous for every shipped provider.
	/// </summary>
	private const int MaxWrappedKeyIdSizeBytes = 512;

	/// <summary>
	/// Minimum valid envelope size: the headers through the wrapped-key blob length, with neither a generation
	/// nor a wrapped key, plus IV + zero-length ciphertext + AuthTag.
	/// </summary>
	private const int MinEnvelopeSizeBytes =
		KeyGenerationOffset + WrappedKeyBlobLengthHeaderSizeBytes + AesGcmIvSizeBytes + AesGcmAuthTagSizeBytes;

	private readonly IEncryptionProvider _encryptionProvider;
	private readonly IKeyManagementProvider? _keyManagement;
	private readonly IOptions<AuditLogEncryptionOptions> _options;
	private readonly ILogger<AuditLogEncryptionService> _logger;

	/// <summary>
	/// Initializes a new instance of the <see cref="AuditLogEncryptionService"/> class without a key
	/// management provider, so encrypted fields carry no key generation.
	/// </summary>
	/// <param name="encryptionProvider">The encryption provider.</param>
	/// <param name="options">The audit log encryption options.</param>
	/// <param name="logger">The logger.</param>
	/// <remarks>
	/// Fields written through this constructor record no key generation, so they identify their key by
	/// handle and version alone. A version is an ordinal that restarts at 1 once key material is destroyed
	/// and re-minted, so two provisionings of one handle can share an identity. Prefer the overload taking
	/// an <see cref="IKeyManagementProvider"/>, which records the generation of the material used.
	/// </remarks>
	public AuditLogEncryptionService(
		IEncryptionProvider encryptionProvider,
		IOptions<AuditLogEncryptionOptions> options,
		ILogger<AuditLogEncryptionService> logger)
		: this(encryptionProvider, null, options, logger)
	{
	}

	/// <summary>
	/// Initializes a new instance of the <see cref="AuditLogEncryptionService"/> class.
	/// </summary>
	/// <param name="encryptionProvider">The encryption provider.</param>
	/// <param name="keyManagement">
	/// The key management provider consulted for the generation of the key material each field is encrypted
	/// under. When <see langword="null"/>, or when it names no generation for the key, fields record none.
	/// </param>
	/// <param name="options">The audit log encryption options.</param>
	/// <param name="logger">The logger.</param>
	public AuditLogEncryptionService(
		IEncryptionProvider encryptionProvider,
		IKeyManagementProvider? keyManagement,
		IOptions<AuditLogEncryptionOptions> options,
		ILogger<AuditLogEncryptionService> logger)
	{
		_encryptionProvider = encryptionProvider ?? throw new ArgumentNullException(nameof(encryptionProvider));
		_keyManagement = keyManagement;
		_options = options ?? throw new ArgumentNullException(nameof(options));
		_logger = logger ?? throw new ArgumentNullException(nameof(logger));
	}

	/// <inheritdoc />
	public async Task<EncryptedAuditEntry> EncryptAsync(
		AuditEvent entry,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(entry);

		var opts = _options.Value;
		var fieldsToEncrypt = opts.EncryptFields;
		var keyId = opts.KeyIdentifier ?? "audit-encryption-key";

		try
		{
			var fieldValues = ExtractFieldValues(entry);
			var encryptedFields = new Dictionary<string, byte[]>();
			var clearFields = new Dictionary<string, string>();

			// Resolved once per entry rather than per field: every field of one entry is encrypted under the
			// same handle, and a second read could observe a rotation mid-entry.
			var keyGeneration = await ResolveKeyGenerationAsync(keyId, cancellationToken).ConfigureAwait(false);

			foreach (var (fieldName, fieldValue) in fieldValues)
			{
				if (fieldValue is null)
				{
					continue;
				}

				if (fieldsToEncrypt.Contains(fieldName))
				{
					var plaintext = Encoding.UTF8.GetBytes(fieldValue);
					var context = new EncryptionContext { KeyId = keyId, KeyGeneration = keyGeneration };
					var encrypted = await _encryptionProvider.EncryptAsync(
						plaintext, context, cancellationToken).ConfigureAwait(false);

					// Envelope format:
					// [FmtVer:1][KeyVersion:4][GenLen:1][Generation:GenLen][WrapLen:2][WrappedKey:WrapLen]
					//   [IV:12][Ciphertext:N][AuthTag:16].
					// Byte 0 is the envelope format version (so decryption can reject an unknown/future
					// layout); the exact key version is persisted so decryption resolves the same key
					// after rotation (hardcoding v1 caused AAD mismatch / KeyNotFound once the key rotates).
					//
					// The generation is persisted from the value the provider returns, which is the value it
					// built the associated data from, so the envelope can never carry a generation the
					// authentication tag was not computed over. A generation is fixed-width, so the length
					// header is zero or KeyGenerationSizeBytes, and zero-length means the key provider named
					// no generation -- recorded as absent rather than filled with a well-formed-looking value.
					var storedGeneration = encrypted.KeyGeneration ?? string.Empty;

					// THE WRAPPED DATA KEY TRAVELS WITH THE CIPHERTEXT, and on a wrapping-only key service it
					// is the only copy of the data key that will ever exist. The key service holds the
					// key-encryption key and exports no bytes, so a handle and a version name a key nobody
					// can hand over: dropping the wrap here left a host that wrote successfully and threw on
					// every read, with the plaintext already gone. An empty length records "encrypted under
					// raw key material" explicitly rather than by the field's absence.
					var wrap = encrypted.WrappedKey;
					var wrapBlob = wrap?.CiphertextBlob ?? [];
					var wrapKeyId = wrap?.WrappingKeyId is { Length: > 0 } id
						? Encoding.UTF8.GetBytes(id)
						: [];
					var wrapAlgorithm = wrap?.Algorithm is { Length: > 0 } alg
						? Encoding.UTF8.GetBytes(alg)
						: [];

					if (wrapBlob.Length > MaxWrappedKeyBlobSizeBytes
						|| wrapKeyId.Length > MaxWrappedKeyIdSizeBytes
						|| wrapAlgorithm.Length > byte.MaxValue)
					{
						throw new EncryptionException(
							$"The key management provider returned a wrapped data key this envelope format " +
							$"cannot carry for field '{fieldName}' (blob {wrapBlob.Length} of " +
							$"{MaxWrappedKeyBlobSizeBytes} bytes, identity {wrapKeyId.Length} of " +
							$"{MaxWrappedKeyIdSizeBytes}, algorithm {wrapAlgorithm.Length} of " +
							$"{byte.MaxValue}). The field was NOT written, deliberately: an envelope that " +
							$"silently dropped its wrapped data key would write successfully and throw on " +
							$"every read, with the plaintext already gone.");
					}

					// The region is present only when there is a blob to carry: a zero blob length closes it,
					// so a payload encrypted under raw key material pays two bytes and nothing more.
					var wrapRegionSize = WrappedKeyBlobLengthHeaderSizeBytes
						+ (wrapBlob.Length == 0
							? 0
							: wrapBlob.Length
								+ WrappedKeyIdLengthHeaderSizeBytes + wrapKeyId.Length
								+ WrappedKeyAlgorithmLengthHeaderSizeBytes + wrapAlgorithm.Length);

					var wrapRegionOffset = KeyGenerationOffset + storedGeneration.Length;
					var ivOffset = wrapRegionOffset + wrapRegionSize;
					var envelope = new byte[
						ivOffset + encrypted.Iv.Length + encrypted.Ciphertext.Length + encrypted.AuthTag!.Length];
					envelope[0] = CurrentEnvelopeFormatVersion;
					BinaryPrimitives.WriteInt32LittleEndian(
						envelope.AsSpan(KeyVersionOffset, KeyVersionHeaderSizeBytes), encrypted.KeyVersion);
					envelope[KeyGenerationLengthOffset] = checked((byte)storedGeneration.Length);
					_ = Encoding.ASCII.GetBytes(
						storedGeneration, envelope.AsSpan(KeyGenerationOffset, storedGeneration.Length));

					var wrapCursor = wrapRegionOffset;
					BinaryPrimitives.WriteUInt16LittleEndian(
						envelope.AsSpan(wrapCursor, WrappedKeyBlobLengthHeaderSizeBytes),
						checked((ushort)wrapBlob.Length));
					wrapCursor += WrappedKeyBlobLengthHeaderSizeBytes;
					if (wrapBlob.Length > 0)
					{
						wrapBlob.CopyTo(envelope, wrapCursor);
						wrapCursor += wrapBlob.Length;
						BinaryPrimitives.WriteUInt16LittleEndian(
							envelope.AsSpan(wrapCursor, WrappedKeyIdLengthHeaderSizeBytes),
							checked((ushort)wrapKeyId.Length));
						wrapCursor += WrappedKeyIdLengthHeaderSizeBytes;
						wrapKeyId.CopyTo(envelope, wrapCursor);
						wrapCursor += wrapKeyId.Length;
						envelope[wrapCursor] = checked((byte)wrapAlgorithm.Length);
						wrapCursor += WrappedKeyAlgorithmLengthHeaderSizeBytes;
						wrapAlgorithm.CopyTo(envelope, wrapCursor);
					}

					encrypted.Iv.CopyTo(envelope, ivOffset);
					encrypted.Ciphertext.CopyTo(envelope, ivOffset + encrypted.Iv.Length);
					encrypted.AuthTag.CopyTo(
						envelope, ivOffset + encrypted.Iv.Length + encrypted.Ciphertext.Length);
					encryptedFields[fieldName] = envelope;
				}
				else
				{
					clearFields[fieldName] = fieldValue;
				}
			}

			LogAuditLogEncryptionCompleted(entry.EventId, encryptedFields.Count);

			return new EncryptedAuditEntry
			{
				EventId = entry.EventId,
				EncryptedFields = encryptedFields,
				ClearFields = clearFields,
				KeyIdentifier = keyId,
				Algorithm = opts.EncryptionAlgorithm
			};
		}
		catch (Exception ex)
		{
			LogAuditLogEncryptionFailed(entry.EventId, ex);
			throw;
		}
	}

	/// <inheritdoc />
	public async Task<AuditEvent> DecryptAsync(
		EncryptedAuditEntry encryptedEntry,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(encryptedEntry);

		try
		{
			var decryptedValues = new Dictionary<string, string>(encryptedEntry.ClearFields);

			foreach (var (fieldName, envelope) in encryptedEntry.EncryptedFields)
			{
				if (envelope.Length < MinEnvelopeSizeBytes)
				{
					throw new EncryptionException(
						$"Encrypted field '{fieldName}' data is too short for envelope format " +
						$"(expected at least {MinEnvelopeSizeBytes} bytes, got {envelope.Length}).");
				}

				// Envelope format:
				// [FmtVer:1][KeyVersion:4][GenLen:1][Generation:GenLen][WrapLen:2][WrappedKey:WrapLen]
				//   [IV:12][Ciphertext:N][AuthTag:16].
				// Validate the format version (byte 0) first so an unknown/future layout is a surfaced
				// error rather than a misparse.
				//
				// A version this reader does not know is refused by NAME. Reading it as the current layout
				// would misplace every field after the headers and surface as an authentication-tag
				// mismatch, which on an audit trail reads as corrupted evidence. The two call for opposite
				// responses: a format this reader cannot parse needs a reader that can, while a failed
				// authentication tag means the stored bytes no longer are what was written.
				var formatVersion = envelope[0];
				if (formatVersion != CurrentEnvelopeFormatVersion)
				{
					throw new EncryptionException(
						$"Encrypted field '{fieldName}' was written in audit envelope format version " +
						$"{formatVersion}, which this version of the framework cannot read (it reads format " +
						$"version {CurrentEnvelopeFormatVersion}). The stored data is intact and is not " +
						$"corrupt: each earlier format lacks a field the current one binds into the " +
						$"authentication tag -- version 1 carries no key generation, and versions 1 and 2 " +
						$"carry no wrapped data key -- so it cannot be authenticated against the current " +
						$"format. Decrypt it with the version of the framework that wrote it, or re-encrypt " +
						$"it in the current format, before reading it here.");
				}

				// Read the persisted key version so decryption resolves the exact key version
				// used at encryption time. Hardcoding v1 here caused AAD mismatch / KeyNotFound
				// for any field encrypted after the first key rotation.
				var keyVersion = BinaryPrimitives.ReadInt32LittleEndian(envelope.AsSpan(KeyVersionOffset, KeyVersionHeaderSizeBytes));

				// The generation is taken from the envelope, never from key metadata, so decryption binds the
				// generation the tag was computed over rather than whichever one is current now.
				var generationLength = envelope[KeyGenerationLengthOffset];
				if (generationLength is not (0 or KeyGenerationSizeBytes))
				{
					throw new EncryptionException(
						$"Encrypted field '{fieldName}' declares a key generation of {generationLength} bytes; " +
						$"a key generation is {KeyGenerationSizeBytes} bytes, and zero means none was " +
						$"recorded. The envelope is malformed and was not decrypted.");
				}

				// The wrapped data key is read from the envelope rather than re-requested from the key
				// service, for the same reason the generation is: on a wrapping-only provider the service
				// cannot hand one back, and the one that sealed this payload is the only thing that unwraps it.
				var wrappedDataKey = ReadWrappedDataKey(
					envelope, KeyGenerationOffset + generationLength, fieldName, out var ivOffset);

				if (envelope.Length < ivOffset + AesGcmIvSizeBytes + AesGcmAuthTagSizeBytes)
				{
					throw new EncryptionException(
						$"Encrypted field '{fieldName}' data is too short for envelope format " +
						$"(expected at least {ivOffset + AesGcmIvSizeBytes + AesGcmAuthTagSizeBytes} bytes " +
						$"for a {generationLength}-byte key generation and its wrapped data key, got " +
						$"{envelope.Length}).");
				}

				var keyGeneration = generationLength == 0
					? null
					: Encoding.ASCII.GetString(envelope.AsSpan(KeyGenerationOffset, generationLength));
				var iv = envelope.AsSpan(ivOffset, AesGcmIvSizeBytes).ToArray();
				var authTag = envelope.AsSpan(envelope.Length - AesGcmAuthTagSizeBytes, AesGcmAuthTagSizeBytes).ToArray();
				var actualCiphertext = envelope.AsSpan(
					ivOffset + AesGcmIvSizeBytes,
					envelope.Length - ivOffset - AesGcmIvSizeBytes - AesGcmAuthTagSizeBytes).ToArray();

				var encrypted = new EncryptedData
				{
					Ciphertext = actualCiphertext,
					KeyId = encryptedEntry.KeyIdentifier,
					KeyVersion = keyVersion,
					Algorithm = encryptedEntry.Algorithm,
					Iv = iv,
					AuthTag = authTag,
					KeyGeneration = keyGeneration,
					WrappedKey = wrappedDataKey
				};

				var context = new EncryptionContext
				{
					KeyId = encryptedEntry.KeyIdentifier,
					KeyGeneration = keyGeneration
				};
				var plaintext = await _encryptionProvider.DecryptAsync(
					encrypted, context, cancellationToken).ConfigureAwait(false);
				decryptedValues[fieldName] = Encoding.UTF8.GetString(plaintext);
			}

			LogAuditLogDecryptionCompleted(encryptedEntry.EventId);

			return ReconstructAuditEvent(encryptedEntry.EventId, decryptedValues);
		}
		catch (Exception ex)
		{
			LogAuditLogEncryptionFailed(encryptedEntry.EventId, ex);
			throw;
		}
	}

	/// <summary>
	/// Reads the generation of the key material a field will be encrypted under, as the characters the
	/// envelope stores and the associated data binds.
	/// </summary>
	/// <remarks>
	/// Returns <see langword="null"/> when no key management provider was supplied, or when the provider
	/// names no generation for the key: an absent generation is recorded as absent on both the write and the
	/// read, never replaced with a substitute, because a generation nothing minted would key a destruction
	/// record that does not describe this key material.
	/// </remarks>
	private async Task<string?> ResolveKeyGenerationAsync(string keyId, CancellationToken cancellationToken)
	{
		if (_keyManagement is null)
		{
			return null;
		}

		var keyMetadata = await _keyManagement.GetKeyAsync(keyId, cancellationToken).ConfigureAwait(false);
		return keyMetadata?.Generation?.ToString();
	}

	private static Dictionary<string, string?> ExtractFieldValues(AuditEvent entry) =>
		new()
		{
			[nameof(AuditEvent.EventId)] = entry.EventId,
			[nameof(AuditEvent.EventType)] = entry.EventType.ToString(),
			[nameof(AuditEvent.Action)] = entry.Action,
			[nameof(AuditEvent.Outcome)] = entry.Outcome.ToString(),
			[nameof(AuditEvent.Timestamp)] = entry.Timestamp.ToString("O", CultureInfo.InvariantCulture),
			[nameof(AuditEvent.ActorId)] = entry.ActorId,
			[nameof(AuditEvent.ActorType)] = entry.ActorType,
			[nameof(AuditEvent.ResourceId)] = entry.ResourceId,
			[nameof(AuditEvent.ResourceType)] = entry.ResourceType,
			[nameof(AuditEvent.TenantId)] = entry.TenantId,
			[nameof(AuditEvent.CorrelationId)] = entry.CorrelationId,
			[nameof(AuditEvent.IpAddress)] = entry.IpAddress,
			[nameof(AuditEvent.Reason)] = entry.Reason
		};

	private static AuditEvent ReconstructAuditEvent(string eventId, Dictionary<string, string> values) =>
		new()
		{
			EventId = eventId,
			EventType = Enum.TryParse<AuditEventType>(values.GetValueOrDefault(nameof(AuditEvent.EventType)), out var et) ? et : AuditEventType.System,
			Action = values.GetValueOrDefault(nameof(AuditEvent.Action)) ?? string.Empty,
			Outcome = Enum.TryParse<AuditOutcome>(values.GetValueOrDefault(nameof(AuditEvent.Outcome)), out var ao) ? ao : AuditOutcome.Success,
			Timestamp = DateTimeOffset.TryParse(values.GetValueOrDefault(nameof(AuditEvent.Timestamp)), CultureInfo.InvariantCulture, DateTimeStyles.None, out var ts) ? ts : DateTimeOffset.UtcNow,
			ActorId = values.GetValueOrDefault(nameof(AuditEvent.ActorId)) ?? string.Empty,
			ActorType = values.GetValueOrDefault(nameof(AuditEvent.ActorType)),
			ResourceId = values.GetValueOrDefault(nameof(AuditEvent.ResourceId)),
			ResourceType = values.GetValueOrDefault(nameof(AuditEvent.ResourceType)),
			TenantId = values.GetValueOrDefault(nameof(AuditEvent.TenantId)),
			CorrelationId = values.GetValueOrDefault(nameof(AuditEvent.CorrelationId)),
			IpAddress = values.GetValueOrDefault(nameof(AuditEvent.IpAddress)),
			Reason = values.GetValueOrDefault(nameof(AuditEvent.Reason))
		};

	/// <summary>
	/// Reads the wrapped-data-key region an envelope opens at <paramref name="regionOffset"/>, and reports
	/// where the region ends so the caller can locate the IV.
	/// </summary>
	/// <remarks>
	/// Every length is bounded before it is used as an offset. A corrupt length that was trusted would slice
	/// the ciphertext at an arbitrary point and surface as an authentication-tag mismatch — and on an audit
	/// trail a tag mismatch reads as tampering, which is the one diagnosis a parsing bug must not manufacture.
	/// </remarks>
	private static WrappedDataKey? ReadWrappedDataKey(
		byte[] envelope,
		int regionOffset,
		string fieldName,
		out int endOffset)
	{
		if (envelope.Length < regionOffset + WrappedKeyBlobLengthHeaderSizeBytes)
		{
			throw new EncryptionException(
				$"Encrypted field '{fieldName}' ends before its wrapped-data-key length header. The envelope " +
				$"is malformed and was not decrypted.");
		}

		var blobLength = BinaryPrimitives.ReadUInt16LittleEndian(
			envelope.AsSpan(regionOffset, WrappedKeyBlobLengthHeaderSizeBytes));
		var cursor = regionOffset + WrappedKeyBlobLengthHeaderSizeBytes;

		// A zero blob length closes the region: the payload was encrypted under raw key material.
		if (blobLength == 0)
		{
			endOffset = cursor;
			return null;
		}

		if (blobLength > MaxWrappedKeyBlobSizeBytes)
		{
			throw new EncryptionException(
				$"Encrypted field '{fieldName}' declares a wrapped data key of {blobLength} bytes, which " +
				$"exceeds the {MaxWrappedKeyBlobSizeBytes}-byte maximum. The envelope is malformed and was " +
				$"not decrypted.");
		}

		if (envelope.Length < cursor + blobLength + WrappedKeyIdLengthHeaderSizeBytes)
		{
			throw new EncryptionException(
				$"Encrypted field '{fieldName}' declares a {blobLength}-byte wrapped data key but ends " +
				$"before it and its wrapping-key identity header. The envelope is malformed and was not " +
				$"decrypted.");
		}

		var blob = envelope.AsSpan(cursor, blobLength).ToArray();
		cursor += blobLength;

		var keyIdLength = BinaryPrimitives.ReadUInt16LittleEndian(
			envelope.AsSpan(cursor, WrappedKeyIdLengthHeaderSizeBytes));
		cursor += WrappedKeyIdLengthHeaderSizeBytes;

		if (keyIdLength > MaxWrappedKeyIdSizeBytes
			|| envelope.Length < cursor + keyIdLength + WrappedKeyAlgorithmLengthHeaderSizeBytes)
		{
			throw new EncryptionException(
				$"Encrypted field '{fieldName}' declares a wrapping-key identity of {keyIdLength} bytes, " +
				$"which does not fit the envelope or exceeds the {MaxWrappedKeyIdSizeBytes}-byte maximum. " +
				$"The envelope is malformed and was not decrypted.");
		}

		// Zero length is the provider that embeds its key identity in the blob, which the contract permits.
		var keyId = keyIdLength == 0
			? null
			: Encoding.UTF8.GetString(envelope.AsSpan(cursor, keyIdLength));
		cursor += keyIdLength;

		var algorithmLength = envelope[cursor];
		cursor += WrappedKeyAlgorithmLengthHeaderSizeBytes;

		if (envelope.Length < cursor + algorithmLength)
		{
			throw new EncryptionException(
				$"Encrypted field '{fieldName}' declares a wrapping algorithm of {algorithmLength} bytes but " +
				$"ends before it. The envelope is malformed and was not decrypted.");
		}

		var algorithm = algorithmLength == 0
			? null
			: Encoding.UTF8.GetString(envelope.AsSpan(cursor, algorithmLength));
		cursor += algorithmLength;

		endOffset = cursor;
		return new WrappedDataKey
		{
			CiphertextBlob = blob,
			WrappingKeyId = keyId,
			Algorithm = algorithm
		};
	}

	[LoggerMessage(
		ComplianceEventId.AuditLogEncryptionCompleted,
		LogLevel.Debug,
		"Audit log entry {EventId} encrypted. Fields encrypted: {FieldCount}")]
	private partial void LogAuditLogEncryptionCompleted(string eventId, int fieldCount);

	[LoggerMessage(
		ComplianceEventId.AuditLogDecryptionCompleted,
		LogLevel.Debug,
		"Audit log entry {EventId} decrypted")]
	private partial void LogAuditLogDecryptionCompleted(string eventId);

	[LoggerMessage(
		ComplianceEventId.AuditLogEncryptionFailed,
		LogLevel.Error,
		"Audit log encryption/decryption failed for entry {EventId}")]
	private partial void LogAuditLogEncryptionFailed(string eventId, Exception exception);
}
