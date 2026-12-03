// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;
using System.Security.Cryptography;

using Azure;
using Azure.Core;
using Azure.Identity;
using Azure.Security.KeyVault.Keys;
using Azure.Security.KeyVault.Keys.Cryptography;

using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using DispatchEncryptionAlgorithm = Excalibur.Compliance.EncryptionAlgorithm;

namespace Excalibur.Compliance.Azure;

/// <summary>
/// Azure Key Vault implementation of <see cref="IKeyManagementProvider" /> and <see cref="IKeyManagementAdmin" />.
/// </summary>
/// <remarks>
/// <para> This provider integrates with Azure Key Vault for enterprise-grade key management:
/// <list type="bullet">
/// <item> HSM-backed keys with FIPS 140-2 Level 2 validation (Premium tier) </item>
/// <item> Automatic key rotation support </item>
/// <item> Multi-region disaster recovery </item>
/// <item> RBAC-based access control </item>
/// </list>
/// </para>
/// <para>
/// <strong> Important: </strong> This provider performs server-side cryptographic operations. Key material never leaves Azure Key Vault,
/// providing maximum security.
/// </para>
/// <para>
/// <strong>Key versions are DERIVED here, not observed, and the difference is observable.</strong> Azure Key
/// Vault versions are opaque identifiers with no ordinal — the service exposes no "version 3" — while
/// <see cref="KeyMetadata.Version"/> is an integer, so this provider derives one from each opaque identifier.
/// The derivation is deterministic and stable across processes, but it is NOT injective: two versions of one
/// key can derive the same number. When that happens <see cref="GetKeyVersionAsync"/> RAISES rather than
/// resolving one of the candidates, because returning one would describe a version the caller did not ask
/// for, and the number forms part of the data that authenticates an encrypted value — so the mismatch would
/// surface later as a failed authentication tag on a value whose key is healthy. A wrapped envelope does not
/// depend on the number: it records the versioned key URI that wrapped it, and
/// <see cref="GetWrappingKeyVersionAsync"/> resolves that exact version.
/// </para>
/// <para>
/// <strong>Deleting a key here removes every version of it.</strong> Azure Key Vault has no per-version
/// delete, so destruction is whole-key and a question about one version's destruction is answered by the
/// state of the key. That is a property of the service, not a simplification by this provider.
/// </para>
/// </remarks>
public sealed partial class AzureKeyVaultProvider : IKeyManagementProvider, IDurableKeyProvider, IKeyManagementAdmin, IKeyDestructionStatusProvider, IDisposable
{
	private readonly KeyClient _keyClient;
	private readonly ConcurrentDictionary<string, CryptographyClient> _cryptoClients = new();

	// One credential for the provider's lifetime: a credential per call is a token acquisition per call.
	private readonly TokenCredential _credential;

	// Wrap/unwrap clients keyed by versioned key URI, so a cached token is reused across messages.
	private readonly ConcurrentDictionary<string, CryptographyClient> _wrapClients = new(StringComparer.OrdinalIgnoreCase);
	private readonly IMemoryCache _cache;
	private readonly ILogger<AzureKeyVaultProvider> _logger;
	private readonly AzureKeyVaultOptions _options;
	private readonly SemaphoreSlim _rateLimitSemaphore = new(10, 10); // Limit concurrent operations
	private volatile bool _disposed;

	/// <summary>
	/// The tag carrying the identifier of the material LINEAGE at a key name.
	/// </summary>
	/// <remarks>
	/// A named constant rather than an inline literal, unlike the other tags in this file, because a
	/// misspelling here does not fail: the read simply finds nothing, the generation reads as absent, and a
	/// crypto-shredded field becomes unreadable rather than throwing anywhere a test would see.
	/// </remarks>
	private const string GenerationTag = "excalibur:generation";

	/// <summary>
	/// How many times a mint is attempted before giving up, when each version created turns out to share its
	/// number with another version of the key.
	/// </summary>
	private const int MintAttempts = 3;

	/// <summary>
	/// Marks a version that <see cref="SuspendKeyAsync"/> disabled. A version disabled by anything else does
	/// not carry it, which is how reactivation knows what to re-enable.
	/// </summary>
	private const string SuspendedTag = "excalibur:suspended";

	/// <summary>
	/// The operations every key version this provider mints is permitted, named in the request rather than
	/// left to the vault: wrapping and unwrapping a data key, which is all this provider does with a key, and
	/// encrypting and decrypting.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <b>Deliberately a superset of what the provider calls.</b> Whether the service requires the decrypt
	/// operation before it will unwrap is UNVERIFIED: its documentation does not say. The Lowkey Vault emulator
	/// does require it, refusing an unwrap on a key permitted only wrapKey and unwrapKey. The two possible
	/// mistakes are not symmetric. One operation too many costs a little privilege on a key that can already
	/// unwrap every data key it protects; one too few makes every unwrap fail, which is every decryption.
	/// </para>
	/// <para>
	/// Stated rather than left to the vault because what a vault assigns when a create names no operations is
	/// not something this provider can rely on.
	/// </para>
	/// </remarks>
	private static readonly KeyOperation[] MintedKeyOperations =
		[KeyOperation.WrapKey, KeyOperation.UnwrapKey, KeyOperation.Encrypt, KeyOperation.Decrypt];

	/// <summary>
	/// Mints an identifier for a newly provisioned material lineage, as the tag value that carries it.
	/// </summary>
	/// <remarks>
	/// The CSPRNG lives in <see cref="KeyGeneration.Mint"/> rather than here, so every provider mints the same
	/// way and none can drift to a weaker source. This only renders it for the tag.
	/// </remarks>
	private static string MintGeneration() => KeyGeneration.Mint().ToString();

	/// <summary>
	/// Initializes a new instance of the <see cref="AzureKeyVaultProvider" /> class.
	/// </summary>
	/// <param name="options"> The Azure Key Vault configuration options. </param>
	/// <param name="cache"> The memory cache for caching key metadata. </param>
	/// <param name="logger"> The logger for diagnostics. </param>
	/// <exception cref="ArgumentNullException"> Thrown when options, cache, or logger is null. </exception>
	/// <exception cref="ArgumentException"> Thrown when VaultUri is not configured. </exception>
	public AzureKeyVaultProvider(
		IOptions<AzureKeyVaultOptions> options,
		IMemoryCache cache,
		ILogger<AzureKeyVaultProvider> logger)
		: this(options, cache, logger, keyClient: null)
	{
	}

	/// <summary>
	/// Initializes a new instance of the <see cref="AzureKeyVaultProvider" /> class over a caller-supplied
	/// <see cref="KeyClient" />.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Use this when the vault client needs configuration this provider does not model -- a custom retry or
	/// transport policy, a proxy, a sovereign or air-gapped cloud, or a credential assembled elsewhere. Register
	/// a <see cref="KeyClient" /> in the container and the registration extension passes it here; otherwise this
	/// provider builds one from <see cref="AzureKeyVaultOptions" /> as before.
	/// </para>
	/// <para>
	/// It is also the seam tests substitute the vault through. Before it existed the only way in was to reflect
	/// on the private field holding the client, which is not a seam a consumer can use and which left this
	/// provider's own behaviour unreachable from a unit test -- that is how a silent defect on the field-decrypt
	/// path came to ship with no arm covering it.
	/// </para>
	/// </remarks>
	/// <param name="options"> The Azure Key Vault configuration options. </param>
	/// <param name="cache"> The memory cache for caching key metadata. </param>
	/// <param name="logger"> The logger for diagnostics. </param>
	/// <param name="keyClient">
	/// The vault client to use, or <see langword="null" /> to build one from <paramref name="options" />.
	/// </param>
	/// <exception cref="ArgumentNullException"> Thrown when options, cache, or logger is null. </exception>
	/// <exception cref="ArgumentException"> Thrown when VaultUri is not configured. </exception>
	public AzureKeyVaultProvider(
		IOptions<AzureKeyVaultOptions> options,
		IMemoryCache cache,
		ILogger<AzureKeyVaultProvider> logger,
		KeyClient? keyClient)
	{
		ArgumentNullException.ThrowIfNull(options);
		ArgumentNullException.ThrowIfNull(cache);
		ArgumentNullException.ThrowIfNull(logger);

		_options = options.Value;
		_cache = cache;
		_logger = logger;

		// Required even when a client is supplied: the vault URI identifies this provider in its diagnostics, and
		// a provider that cannot say which vault it is talking to is not a provider a consumer can audit.
		if (_options.VaultUri is null)
		{
			throw new ArgumentException(Resources.AzureKeyVaultProvider_VaultUriRequired, nameof(options));
		}

		_credential = _options.Credential ?? new DefaultAzureCredential();
		_keyClient = keyClient ?? new KeyClient(_options.VaultUri, _credential, _options.KeyClientOptions);

		LogProviderInitialized(_options.VaultUri);
	}

	/// <inheritdoc />
	public async Task<KeyMetadata?> GetKeyAsync(string keyId, CancellationToken cancellationToken)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		ArgumentException.ThrowIfNullOrEmpty(keyId);

		var cacheKey = GetCacheKey(keyId);
		if (_cache.TryGetValue(cacheKey, out KeyMetadata? cached))
		{
			return cached;
		}

		await _rateLimitSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			var keyName = GetKeyName(keyId);

			try
			{
				var response = await _keyClient.GetKeyAsync(keyName, cancellationToken: cancellationToken).ConfigureAwait(false);

				var metadata = MapToKeyMetadata(keyId, response.Value);
				CacheMetadata(cacheKey, metadata);

				return metadata;
			}
			catch (RequestFailedException ex) when (ex.Status is 404 or 403)
			{
				if (await FindDisabledVersionAsync(keyName, versionId: null, cancellationToken).ConfigureAwait(false) is { } disabled)
				{
					return MapPropertiesToKeyMetadata(keyId, disabled, keyType: null, isCurrent: true);
				}

				if (ex.Status != 404)
				{
					throw;
				}

				LogKeyNotFound(keyId);
				return null;
			}
		}
		finally
		{
			_ = _rateLimitSemaphore.Release();
		}
	}

	/// <inheritdoc />
	public async Task<KeyMetadata?> GetKeyVersionAsync(string keyId, int version, CancellationToken cancellationToken)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		ArgumentException.ThrowIfNullOrEmpty(keyId);

		var cacheKey = GetCacheKey(keyId, version);
		if (_cache.TryGetValue(cacheKey, out KeyMetadata? cached))
		{
			return cached;
		}

		await _rateLimitSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			var keyName = GetKeyName(keyId);

			// One listing answers both questions this read has: which version reports the number asked for, and
			// which version is the current one. No request is added to learn the second.
			var versions = await AzureKeyVersions.ListNewestFirstAsync(_keyClient, keyName, cancellationToken).ConfigureAwait(false);
			var resolvedVersion = ResolveVersionId(keyId, versions, version);
			var currentVersion = versions?[0].Version;

			if (resolvedVersion is not null && AzureKeyVersions.CurrentIsUnsettled(versions))
			{
				// Several versions share the newest creation instant and none replaced another -- two callers
				// provisioned the key at once -- so the listing cannot say which is current. The vault can, and
				// what it returns by name is what a lookup of the key returns, so the two agree. This one extra
				// read is made only in that case.
				try
				{
					currentVersion = (await _keyClient.GetKeyAsync(keyName, cancellationToken: cancellationToken).ConfigureAwait(false))
						.Value.Properties.Version;
				}
				catch (RequestFailedException ex) when (ex.Status is 404 or 403)
				{
					// The current version is disabled and the vault will not return it; the listing order stands.
				}
			}

			var isCurrent = string.Equals(resolvedVersion, currentVersion, StringComparison.Ordinal);

			if (resolvedVersion is null)
			{
				LogKeyVersionNotFound(keyId, version);
				return null;
			}

			try
			{
				var response = await _keyClient.GetKeyAsync(keyName, resolvedVersion, cancellationToken).ConfigureAwait(false);
				var metadata = MapPropertiesToKeyMetadata(keyId, response.Value.Properties, response.Value.KeyType, isCurrent, version);
				CacheMetadata(cacheKey, metadata);
				return metadata;
			}
			catch (RequestFailedException ex) when (ex.Status is 404 or 403)
			{
				if (FindDisabledVersion(versions, resolvedVersion) is { } disabled)
				{
					return MapPropertiesToKeyMetadata(keyId, disabled, keyType: null, isCurrent, version);
				}

				if (ex.Status != 404)
				{
					throw;
				}

				LogKeyNotFound(keyId);
				return null;
			}
		}
		catch (RequestFailedException ex) when (ex.Status == 404)
		{
			LogKeyNotFound(keyId);
			return null;
		}
		finally
		{
			_ = _rateLimitSemaphore.Release();
		}
	}

	/// <inheritdoc />
	public async Task<IReadOnlyList<KeyMetadata>> ListKeysAsync(
		KeyStatus? status,
		string? purpose,
		CancellationToken cancellationToken)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);

		var results = new List<KeyMetadata>();

		await _rateLimitSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			await foreach (var keyProperties in _keyClient.GetPropertiesOfKeysAsync(cancellationToken))
			{
				// Only include keys with our prefix
				if (!keyProperties.Name.StartsWith(_options.KeyNamePrefix, StringComparison.Ordinal))
				{
					continue;
				}

				var keyId = keyProperties.Name[_options.KeyNamePrefix.Length..];

				// Get full key details
				KeyMetadata metadata;
				try
				{
					var response = await _keyClient.GetKeyAsync(keyProperties.Name, cancellationToken: cancellationToken)
						.ConfigureAwait(false);
					metadata = MapToKeyMetadata(keyId, response.Value);
				}
				catch (RequestFailedException ex) when (ex.Status is 404 or 403)
				{
					// A vault may refuse to return a disabled key. A suspended key is reported rather than dropped
					// from the list. Its version listing is read for that, only on this refused path: the entry
					// in hand names the key but not the version, and a version's number comes from its id.
					if (keyProperties.Enabled == false
						&& await FindDisabledVersionAsync(keyProperties.Name, versionId: null, cancellationToken).ConfigureAwait(false) is { } disabled)
					{
						metadata = MapPropertiesToKeyMetadata(keyId, disabled, keyType: null, isCurrent: true);
					}
					else if (ex.Status == 404)
					{
						// Key was deleted between listing and getting details
						continue;
					}
					else
					{
						throw;
					}
				}

				// Apply filters
				if (status.HasValue && metadata.Status != status.Value)
				{
					continue;
				}

				if (purpose is not null && metadata.Purpose != purpose)
				{
					continue;
				}

				results.Add(metadata);
			}
		}
		finally
		{
			_ = _rateLimitSemaphore.Release();
		}

		return results;
	}

	/// <inheritdoc />
	public async Task<KeyRotationResult> RotateKeyAsync(
		string keyId,
		DispatchEncryptionAlgorithm algorithm,
		string? purpose,
		DateTimeOffset? expiresAt,
		CancellationToken cancellationToken)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		ArgumentException.ThrowIfNullOrEmpty(keyId);

		// Set only when this call refuses a suspended key, so that one refusal escapes the catch-all below that
		// turns every other failure into a failed result.
		var refusedAsSuspended = false;

		await _rateLimitSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			var keyName = GetKeyName(keyId);
			KeyMetadata? previousKeyMetadata = null;

			// Check if key exists
			KeyVaultKey? existingKey = null;
			try
			{
				var existingResponse = await _keyClient.GetKeyAsync(keyName, cancellationToken: cancellationToken).ConfigureAwait(false);
				existingKey = existingResponse.Value;
				previousKeyMetadata = MapToKeyMetadata(keyId, existingKey);
				refusedAsSuspended = previousKeyMetadata.Status == KeyStatus.Suspended;
			}
			catch (RequestFailedException ex) when (ex.Status is 404 or 403)
			{
				// A refused read is not yet "absent": a suspended key is disabled, and a vault may refuse to
				// return a disabled key.
				refusedAsSuspended =
					await FindDisabledVersionAsync(keyName, versionId: null, cancellationToken).ConfigureAwait(false) is not null;

				if (!refusedAsSuspended && ex.Status != 404)
				{
					throw;
				}

				// Otherwise the key doesn't exist, will create new
			}

			if (refusedAsSuspended)
			{
				// Refused rather than rotated. Rotating would add an enabled version to a key that was
				// deliberately taken out of use, and creating one as though the key were absent would do the same
				// while also restarting its version numbering.
				throw new InvalidOperationException(
					$"Key '{keyId}' is suspended and cannot be rotated. Reactivate the key before rotating it.");
			}

			if (existingKey is not null && existingKey.KeyType != KeyType.Rsa && existingKey.KeyType != KeyType.RsaHsm)
			{
				// This provider wraps data keys with RSA and mints only RSA keys. A new version is made by a
				// create request, which must name the key type, and it will not turn a key of another type into
				// an RSA one.
				return KeyRotationResult.Failed(
					$"Key '{keyId}' is a {existingKey.KeyType} key. This provider rotates only the RSA keys it creates.");
			}

			// A NEW VERSION IS MADE BY ONE CREATE REQUEST, for a new key and for a rotation alike: creating
			// under a name that exists adds a version. That request carries the version's tags and permitted
			// operations, so no version ever exists without them -- there is no second request to lose.
			//
			// What a rotation would have inherited is carried explicitly from the current version instead: the
			// key type and the key size. The expiry is the one the caller asked for.
			var createOptions = new CreateRsaKeyOptions(
				keyName,
				hardwareProtected: existingKey is null ? !_options.UseSoftwareKeys : existingKey.KeyType == KeyType.RsaHsm)
			{
				KeySize = existingKey is null ? 2048 : AzureKeyVersions.KeySizeInBits(existingKey.Key.N),
				ExpiresOn = expiresAt,
				Enabled = true
			};
			AddMintedKeyOperations(createOptions);

			// Set tags for metadata
			createOptions.Tags["excalibur:purpose"] = purpose
				?? (existingKey is not null && existingKey.Properties.Tags.TryGetValue("excalibur:purpose", out var priorPurpose)
					? priorPurpose
					: "general");
			createOptions.Tags["excalibur:algorithm"] = algorithm.ToString();
			createOptions.Tags["excalibur:created"] = DateTimeOffset.UtcNow.ToString("O");

			// THE LINEAGE IDENTITY MUST SURVIVE THE ROTATION, and it is written explicitly rather than relied
			// upon. A rotation extends the material lineage, so every envelope already written under this handle
			// keeps naming the same generation; losing it here would strand all of them. An absent tag is an
			// older key provisioned before the lineage identifier existed; it is minted now, which is honest --
			// that handle has no recorded identity to preserve.
			createOptions.Tags[GenerationTag] =
				existingKey is not null
				&& existingKey.Properties.Tags.TryGetValue(GenerationTag, out var priorGeneration)
				&& !string.IsNullOrEmpty(priorGeneration)
					? priorGeneration
					: MintGeneration();

			var minted = await MintVersionAsync(keyId, createOptions, existingKey?.Properties.Version, cancellationToken)
				.ConfigureAwait(false);
			var newMetadata = MapToKeyMetadata(keyId, minted);

			InvalidateCache(keyId);

			if (existingKey is null)
			{
				LogKeyCreated(keyId);
				return KeyRotationResult.Succeeded(newMetadata);
			}

			LogKeyRotated(keyId, minted.Properties.Version);

			// The version read before the rotation was current then and is superseded now.
			return KeyRotationResult.Succeeded(
				newMetadata,
				previousKeyMetadata is { Status: KeyStatus.Active }
					? previousKeyMetadata with { Status = KeyStatus.DecryptOnly }
					: previousKeyMetadata);
		}
		catch (RequestFailedException ex)
		{
			LogKeyRotationFailed(ex, keyId);
			return KeyRotationResult.Failed($"Azure Key Vault error: {ex.Message}");
		}
		catch (Exception ex) when (!refusedAsSuspended)
		{
			LogKeyRotationUnexpectedError(ex, keyId);
			return KeyRotationResult.Failed(ex.Message);
		}
		finally
		{
			_ = _rateLimitSemaphore.Release();
		}
	}

	/// <inheritdoc/>
	/// <remarks>
	/// <para>
	/// <b>Key Vault cannot do this atomically, and that is a property of the backend rather than of this
	/// provider.</b> Creating a key and adding a version to one are the SAME request there -- the create
	/// endpoint adds a version when the name is taken, and it has no conditional form, no
	/// <c>If-None-Match</c> and no create-only flag. So this reads, then creates, and callers that overlap
	/// while the key is absent can each create a version.
	/// </para>
	/// <para>
	/// <b>What it guarantees then is that nothing is lost.</b> Every version a caller was handed stays in the
	/// vault, enabled, and resolves by the number it was handed under. The vault's current version is reported
	/// active; every other one is reported decrypt-only, and a data key wrapped under it still unwraps. A
	/// caller handed a version that has since been superseded should encrypt under what a fresh lookup of the
	/// key returns, not under what it was handed.
	/// </para>
	/// <para>
	/// <b>Each of those versions carries its own generation</b>, because each caller minted one for a key it
	/// believed was new. Provision a key once, ahead of the writes that use it, rather than from several
	/// callers at start-up.
	/// </para>
	/// <para>
	/// A key that is already present when the call begins is never touched: no version is added and none
	/// changes status.
	/// </para>
	/// </remarks>
	public async Task<KeyMetadata> CreateKeyIfAbsentAsync(
		string keyId,
		DispatchEncryptionAlgorithm algorithm,
		string? purpose,
		CancellationToken cancellationToken)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		ArgumentException.ThrowIfNullOrEmpty(keyId);

		var cacheKey = GetCacheKey(keyId);
		if (_cache.TryGetValue(cacheKey, out KeyMetadata? cached) && cached is not null)
		{
			return cached;
		}

		await _rateLimitSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			var keyName = GetKeyName(keyId);

			// The existence check is as short as it can be made, because everything between it and the create
			// is a window in which another caller can also read "absent": one read, and only when that read is
			// refused, the version listing.
			try
			{
				var found = await _keyClient.GetKeyAsync(keyName, cancellationToken: cancellationToken)
					.ConfigureAwait(false);

				var metadata = MapToKeyMetadata(keyId, found.Value);
				CacheMetadata(cacheKey, metadata);
				return metadata;
			}
			catch (RequestFailedException ex) when (ex.Status is 404 or 403)
			{
				// A refused read is not yet "absent": a suspended key is disabled, a vault may refuse to return a
				// disabled key, and creating over it would add a fresh enabled version to a key someone
				// deliberately took out of use. A suspended key exists.
				if (await FindDisabledVersionAsync(keyName, versionId: null, cancellationToken).ConfigureAwait(false) is { } disabled)
				{
					return MapPropertiesToKeyMetadata(keyId, disabled, keyType: null, isCurrent: true);
				}

				if (ex.Status != 404)
				{
					throw;
				}

				// Absent, as expected on this path.
			}

			var createOptions = new CreateRsaKeyOptions(keyName, hardwareProtected: !_options.UseSoftwareKeys)
			{
				KeySize = 2048,
				Enabled = true
			};
			AddMintedKeyOperations(createOptions);

			createOptions.Tags["excalibur:purpose"] = purpose ?? "general";
			createOptions.Tags["excalibur:algorithm"] = algorithm.ToString();
			createOptions.Tags["excalibur:created"] = DateTimeOffset.UtcNow.ToString("O");

			// This path reaches here only when the handle holds nothing, so the material is new and so is its
			// lineage identity. A handle re-occupied after an erasure takes this path and MUST get a different
			// generation from the one that was destroyed, or a read of the erased subject's old ciphertext would
			// find the new key's generation in no ledger row -- or worse, find the destroyed one and tombstone
			// data that is live.
			createOptions.Tags[GenerationTag] = MintGeneration();

			var created = await MintVersionAsync(keyId, createOptions, supersedes: null, cancellationToken).ConfigureAwait(false);

			LogKeyCreated(keyId);
			InvalidateCache(keyId);

			return MapToKeyMetadata(keyId, created);
		}
		finally
		{
			_ = _rateLimitSemaphore.Release();
		}
	}

	/// <inheritdoc />
	/// <remarks>
	/// <para>
	/// Key Vault soft-deletes: a deleted key stays recoverable until the vault purges it at the end of its
	/// retention period. When <paramref name="retentionDays"/> is <c>0</c> -- immediate destruction, which is what
	/// an erasure asks for -- the deleted key is also PURGED, and only a purge the vault accepts is reported as
	/// <see cref="KeyDestructionState.Completed"/>. A vault with purge protection, or a credential without the
	/// purge permission, refuses; the key is then reported as
	/// <see cref="KeyDestructionState.ScheduledIrreversible"/> at the vault's scheduled purge date. Any failure of
	/// the purge falls back to that same outcome: it never reports a completion the vault did not perform, and it
	/// never turns a key that was deleted into an exception.
	/// </para>
	/// <para>
	/// A key that is already soft-deleted is NOT reported as <see cref="KeyDestructionState.NotFound"/>: it still
	/// exists and can still be recovered, so it is handled exactly as a key deleted by this call.
	/// </para>
	/// </remarks>
	public async Task<KeyDestructionOutcome> DeleteKeyAsync(string keyId, int retentionDays, CancellationToken cancellationToken)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		ArgumentException.ThrowIfNullOrEmpty(keyId);

		await _rateLimitSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			var keyName = GetKeyName(keyId);

			DeletedKey? deleted;
			try
			{
				var operation = await _keyClient.StartDeleteKeyAsync(keyName, cancellationToken).ConfigureAwait(false);

				// Wait for deletion to complete
				deleted = (await operation.WaitForCompletionAsync(cancellationToken).ConfigureAwait(false)).Value;
			}
			catch (RequestFailedException ex) when (ex.Status == 404)
			{
				// Not a live key -- but "not live" is not "did not exist". A key soft-deleted earlier (by a previous
				// attempt at this same erasure, for example) answers 404 here while it is still recoverable, and
				// reporting it as NotFound would let an erasure attest it as nothing-to-destroy.
				deleted = await GetDeletedKeyOrNullAsync(keyName, cancellationToken).ConfigureAwait(false);
				if (deleted is null)
				{
					LogKeyNotFoundForDeletion(keyId);
					return KeyDestructionOutcome.NotFound;
				}
			}

			// Invalidate cache
			InvalidateCache(keyId);

			// Remove crypto client
			_ = _cryptoClients.TryRemove(keyId, out _);

			if (retentionDays <= 0 && await TryPurgeDeletedKeyAsync(keyName, keyId, cancellationToken).ConfigureAwait(false))
			{
				return KeyDestructionOutcome.CompletedAt(DateTimeOffset.UtcNow);
			}

			LogKeyScheduledForDeletion(keyId);

			// Prefer the vault's disclosed ScheduledPurgeDate; fall back to the requested/90-day window if unavailable.
			var irreversibleAt = deleted?.ScheduledPurgeDate
				?? DateTimeOffset.UtcNow.AddDays(retentionDays > 0 ? retentionDays : 90);
			return KeyDestructionOutcome.ScheduledAt(irreversibleAt);
		}
		finally
		{
			_ = _rateLimitSemaphore.Release();
		}
	}

	/// <inheritdoc />
	/// <remarks>
	/// Asks the vault directly, bypassing the metadata cache: a live key and a soft-deleted key are both
	/// reported as NOT destroyed, and only a key the vault holds neither live nor in its deleted-keys collection
	/// is reported as destroyed. The two collections cannot be read atomically, and a recovery moves a key from
	/// the deleted collection to the live one, so a single pass of "live, then deleted" could miss a key recovered
	/// between the reads. The deleted collection is therefore read on both sides of the live read: a key is
	/// destroyed only when it is absent from deleted, live and deleted again, in that order. A soft-deleted key is invisible to <see cref="GetKeyAsync"/>, which is why that
	/// lookup cannot answer this question for Key Vault. Reading the deleted-keys collection requires the
	/// <c>keys/get</c> permission; a refusal is thrown, never reported as destroyed.
	/// </remarks>
	public async Task<bool> IsKeyDestroyedAsync(string keyId, CancellationToken cancellationToken)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		ArgumentException.ThrowIfNullOrEmpty(keyId);

		await _rateLimitSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			var keyName = GetKeyName(keyId);
			if (await GetDeletedKeyOrNullAsync(keyName, cancellationToken).ConfigureAwait(false) is not null)
			{
				return false;
			}

			try
			{
				_ = await _keyClient.GetKeyAsync(keyName, cancellationToken: cancellationToken).ConfigureAwait(false);
				return false;
			}
			catch (RequestFailedException ex) when (ex.Status == 404)
			{
				// Not live either -- unless it was deleted again, or is mid-recovery, since the first read.
			}

			return await GetDeletedKeyOrNullAsync(keyName, cancellationToken).ConfigureAwait(false) is null;
		}
		finally
		{
			_ = _rateLimitSemaphore.Release();
		}
	}

	/// <inheritdoc />
	/// <remarks>
	/// <para>
	/// <b>Suspends the key, not one version of it.</b> Every enabled version is disabled, newest first, and
	/// marked as disabled by suspension. Leaving earlier versions enabled would let a suspended key go on
	/// decrypting everything written before its last rotation.
	/// </para>
	/// <para>
	/// A version that is already disabled is left exactly as found and is not marked, so that
	/// <see cref="ReactivateKeyAsync"/> can tell what suspension disabled from what was disabled before it. The
	/// record of which versions were suspended lives on the versions themselves, in the vault; nothing is kept
	/// in this process.
	/// </para>
	/// <para>
	/// <b>If disabling fails part-way, this throws and does not report success.</b> The versions already
	/// disabled stay disabled. Calling it again finishes the job: it disables whatever is still enabled.
	/// </para>
	/// </remarks>
	public async Task<bool> SuspendKeyAsync(string keyId, string reason, CancellationToken cancellationToken)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		ArgumentException.ThrowIfNullOrEmpty(keyId);
		ArgumentException.ThrowIfNullOrEmpty(reason);

		await _rateLimitSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			// Read from the version listing rather than by name: a key that is already suspended may be refused
			// by a read, and it is suspended, not missing.
			var versions = await AzureKeyVersions.ListNewestFirstAsync(_keyClient, GetKeyName(keyId), cancellationToken).ConfigureAwait(false);
			if (versions is null)
			{
				LogKeyNotFoundForSuspension(keyId);
				return false;
			}

			try
			{
				foreach (var properties in versions)
				{
					if (properties.Enabled == false)
					{
						continue;
					}

					properties.Enabled = false;
					properties.Tags[SuspendedTag] = "true";
					properties.Tags["excalibur:suspension_reason"] = reason;
					properties.Tags["excalibur:suspended_at"] = DateTimeOffset.UtcNow.ToString("O");

					_ = await _keyClient.UpdateKeyPropertiesAsync(properties, cancellationToken: cancellationToken).ConfigureAwait(false);
				}
			}
			finally
			{
				// Also after a partial failure: some versions changed, and a cached answer about them is stale.
				InvalidateCache(keyId, versions);
				_ = _cryptoClients.TryRemove(keyId, out _);
			}

			LogKeySuspended(keyId, reason);

			return true;
		}
		finally
		{
			_ = _rateLimitSemaphore.Release();
		}
	}

	/// <inheritdoc />
	/// <remarks>
	/// Re-enables exactly the versions <see cref="SuspendKeyAsync"/> disabled, oldest first so the key reads as
	/// active only once its earlier versions are back, and clears their suspension marks. A version that was
	/// disabled before the suspension carries no mark and stays disabled. If re-enabling fails part-way this
	/// throws; calling it again re-enables the versions still marked.
	/// </remarks>
	public async Task<bool> ReactivateKeyAsync(string keyId, CancellationToken cancellationToken)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		ArgumentException.ThrowIfNullOrEmpty(keyId);

		await _rateLimitSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			// The key being reactivated is disabled, which is exactly the state in which a vault may refuse to
			// return it by name, so its versions are read from the listing.
			var versions = await AzureKeyVersions.ListNewestFirstAsync(_keyClient, GetKeyName(keyId), cancellationToken).ConfigureAwait(false);
			if (versions is null)
			{
				LogKeyNotFoundForReactivation(keyId);
				return false;
			}

			try
			{
				for (var i = versions.Count - 1; i >= 0; i--)
				{
					var properties = versions[i];
					if (!properties.Tags.TryGetValue(SuspendedTag, out var suspended) || suspended != "true")
					{
						continue;
					}

					// The mark is overwritten rather than removed. Removing it can leave no tags at all, and an
					// update that carries no tags does not clear the ones a version has: the version would be
					// enabled again and still read as suspended.
					properties.Enabled = true;
					properties.Tags[SuspendedTag] = "false";
					_ = properties.Tags.Remove("excalibur:suspension_reason");
					_ = properties.Tags.Remove("excalibur:suspended_at");

					_ = await _keyClient.UpdateKeyPropertiesAsync(properties, cancellationToken: cancellationToken).ConfigureAwait(false);
				}
			}
			finally
			{
				InvalidateCache(keyId, versions);
			}

			LogKeyReactivated(keyId);

			return true;
		}
		finally
		{
			_ = _rateLimitSemaphore.Release();
		}
	}

	/// <inheritdoc />
	public async Task<KeyMetadata?> GetActiveKeyAsync(string? purpose, CancellationToken cancellationToken)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);

		var cacheKey = $"active:{purpose ?? "default"}";
		if (_cache.TryGetValue(cacheKey, out KeyMetadata? cached))
		{
			return cached;
		}

		var keys = await ListKeysAsync(KeyStatus.Active, purpose, cancellationToken).ConfigureAwait(false);

		// Return the most recently created active key
		var activeKey = keys
			.Where(k => !k.ExpiresAt.HasValue || k.ExpiresAt.Value > DateTimeOffset.UtcNow)
			// An UNDATED key sorts OLDEST, so it is never chosen as the most recent while any dated key is a
			// candidate. Written as two keys rather than relying on the default comparer ranking null below
			// every value: the direction is a safety property, and it should take a visible edit to reverse.
			.OrderByDescending(k => k.CreatedAt.HasValue)
			.ThenByDescending(k => k.CreatedAt)
			.FirstOrDefault();

		if (activeKey is not null)
		{
			_ = _cache.Set(cacheKey, activeKey, _options.MetadataCacheDuration);
		}

		return activeKey;
	}

	/// <summary>
	/// Gets a cryptography client for performing operations with a specific key.
	/// </summary>
	/// <param name="keyId"> The key identifier. </param>
	/// <param name="cancellationToken"> A token to cancel the operation. </param>
	/// <returns> A cryptography client for the specified key. </returns>
	public async Task<CryptographyClient> GetCryptographyClientAsync(string keyId, CancellationToken cancellationToken)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		ArgumentException.ThrowIfNullOrEmpty(keyId);

		if (_cryptoClients.TryGetValue(keyId, out var existingClient))
		{
			return existingClient;
		}

		var keyName = GetKeyName(keyId);
		var response = await _keyClient.GetKeyAsync(keyName, cancellationToken: cancellationToken).ConfigureAwait(false);

		var client = new CryptographyClient(response.Value.Id, _credential, _options.CryptographyClientOptions);

		_ = _cryptoClients.TryAdd(keyId, client);

		return client;
	}

	/// <inheritdoc />
	public void Dispose()
	{
		if (_disposed)
		{
			return;
		}

		_rateLimitSemaphore.Dispose();
		_cryptoClients.Clear();
		_wrapClients.Clear();
		_disposed = true;

		LogProviderDisposed();
	}

	/// <summary>
	/// The integer version number this provider reports for an Azure Key Vault key version.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Azure Key Vault versions are opaque identifiers with no ordinal -- the service exposes no "version 3" --
	/// while the framework's key metadata carries an <see cref="int"/>. The number is a pure function of the
	/// version identifier the vault assigned (see <see cref="AzureKeyVersions.NumberOf"/>). Nothing is read
	/// from or written to the vault to number a version, so the number is the same from every process, survives
	/// a restore, and cannot be raced.
	/// </para>
	/// <para>
	/// <b>It is load-bearing.</b> The number is written onto every envelope encrypted under an Azure-backed
	/// key and is bound into the associated data, so changing the function strands the numbers already stored.
	/// </para>
	/// <para>
	/// <b>It is NOT injective, and the caller is protected rather than the collision hidden.</b> Two of a
	/// key's versions can map to one number. Version lookup refuses an ambiguous number instead of resolving
	/// one of the candidates, and a mint that lands on a number another version has is not reported.
	/// </para>
	/// </remarks>
	/// <exception cref="InvalidOperationException">The properties name no version.</exception>
	private static int ExtractVersionNumber(KeyProperties properties) =>
		string.IsNullOrEmpty(properties.Version)
			? throw new InvalidOperationException(
				"A version number is derived from the Key Vault version identifier, and these key properties name no version.")
			: AzureKeyVersions.NumberOf(properties.Version);

	/// <summary>
	/// Finds the opaque Key Vault version identifier an integer version number names, refusing a number that more
	/// than one of the key's versions maps to.
	/// </summary>
	/// <returns>The version identifier, or <see langword="null"/> when no version maps to the number.</returns>
	/// <exception cref="EncryptionException">Two or more versions map to the number.</exception>
	// A wrap resolves its version by number, and every encrypt wraps, so without this each encrypted value cost
	// a listing of all the key's versions. A version's number is a function of its identifier and never changes,
	// so a number that resolved to exactly one version is remembered for the metadata cache duration. A number
	// that resolves to nothing, or to more than one version, is never remembered: a version created a moment
	// later must be found, and an ambiguity must be refused every time.
	private async Task<string?> ResolveVersionIdAsync(string keyId, string keyName, int version, CancellationToken cancellationToken)
	{
		var cacheKey = $"azure-version-id:{keyName}:{version}";
		if (_cache.TryGetValue(cacheKey, out string? cached) && cached is not null)
		{
			return cached;
		}

		var resolved = ResolveVersionId(
			keyId, await AzureKeyVersions.ListNewestFirstAsync(_keyClient, keyName, cancellationToken).ConfigureAwait(false), version);
		if (resolved is not null)
		{
			_ = _cache.Set(cacheKey, resolved, _options.MetadataCacheDuration);
		}

		return resolved;
	}

	/// <summary>
	/// Resolves a version number against a version listing already in hand; see
	/// <see cref="ResolveVersionIdAsync"/>.
	/// </summary>
	private static string? ResolveVersionId(string keyId, List<KeyProperties>? versions, int version)
	{
		if (versions is null)
		{
			return null;
		}

		// Azure Key Vault versions are OPAQUE STRINGS with no ordinal, so an integer version is matched by
		// mapping each of the key's versions through the same derivation. That mapping is not injective,
		// and this loop must not resolve an ordinal that more than one version maps to.
		//
		// EVERY match is collected rather than returning the first, because returning the first silently
		// answers about a DIFFERENT version than the caller asked for: the metadata would carry the
		// requested ordinal while naming another version's material. A decrypt then fails its
		// authentication tag with nothing saying why, for a value whose key is present and healthy.
		string? resolvedVersion = null;
		List<string>? ambiguousVersions = null;

		foreach (var keyProperties in versions)
		{
			if (ExtractVersionNumber(keyProperties) != version)
			{
				continue;
			}

			if (resolvedVersion is null)
			{
				resolvedVersion = keyProperties.Version;
				continue;
			}

			(ambiguousVersions ??= [resolvedVersion]).Add(keyProperties.Version);
		}

		if (ambiguousVersions is not null)
		{
			// Refused rather than guessed. The caller asked about one version and this provider cannot say
			// which of these it meant, so it says that instead of choosing.
			throw new EncryptionException(
				$"Key '{keyId}' has {ambiguousVersions.Count} Azure Key Vault versions that map to version "
				+ $"number {version}, so the version cannot be resolved unambiguously. Azure Key Vault "
				+ "versions are opaque identifiers with no ordinal, and this provider derives an integer "
				+ "from each; the derivation is not injective. Resolving one of them would answer about a "
				+ "version the caller did not ask for. Ambiguous versions: "
				+ string.Join(", ", ambiguousVersions))
			{
				ErrorCode = EncryptionErrorCode.Unknown
			};
		}

		return resolvedVersion;
	}

	/// <summary>
	/// Creates a key version and returns it, unless its number is one another version of the key already has,
	/// in which case it is not reported and another is created.
	/// </summary>
	/// <param name="keyId">The key identifier, for diagnostics.</param>
	/// <param name="createOptions">The create request; its name may or may not exist already.</param>
	/// <param name="supersedes">The identifier of the version this one replaces, or null for a new key.</param>
	/// <param name="cancellationToken">A token to cancel the operation.</param>
	/// <remarks>
	/// <para>
	/// A number is a function of the identifier the vault assigns, so it is known only after the create
	/// commits. The versions are then listed, and if the new one shares its number with another the caller is
	/// never told about it: a lookup by that number would be refused as ambiguous. Each further attempt replaces
	/// the version made by the one before. The attempts are bounded, and exhausting them throws.
	/// </para>
	/// <para>
	/// The colliding version stays in the vault -- a single version cannot be removed -- so the OTHER version
	/// that shares its number can no longer be looked up by number either. That is the loud, improbable outcome
	/// this design accepts; what the guard prevents is handing out a number that was ambiguous from the start.
	/// </para>
	/// </remarks>
	private async Task<KeyVaultKey> MintVersionAsync(
		string keyId, CreateRsaKeyOptions createOptions, string? supersedes, CancellationToken cancellationToken)
	{
		for (var attempt = 1; attempt <= MintAttempts; attempt++)
		{
			if (supersedes is not null)
			{
				createOptions.Tags[AzureKeyVersions.SupersedesTag] = supersedes;
			}

			var created = (await _keyClient.CreateRsaKeyAsync(createOptions, cancellationToken).ConfigureAwait(false)).Value;
			var number = ExtractVersionNumber(created.Properties);
			var sharing = 0;

			foreach (var properties in await AzureKeyVersions.ListNewestFirstAsync(_keyClient, createOptions.Name, cancellationToken).ConfigureAwait(false) ?? [])
			{
				if (ExtractVersionNumber(properties) == number)
				{
					sharing++;
				}
			}

			if (sharing <= 1)
			{
				return created;
			}

			supersedes = created.Properties.Version;
		}

		throw new EncryptionException(
			$"Key '{keyId}': {MintAttempts} key versions in a row were each assigned a version number another "
			+ "version of the key already has, so none of them can be reported. Version numbers are derived from "
			+ "the identifiers Azure Key Vault assigns; repeated collisions are not expected and are worth investigating.")
		{
			ErrorCode = EncryptionErrorCode.Unknown
		};
	}

	private static KeyStatus DetermineKeyStatus(KeyProperties properties)
	{
		if (properties.Tags.TryGetValue(SuspendedTag, out var suspended) && suspended == "true")
		{
			return KeyStatus.Suspended;
		}

		if (properties.Enabled != true)
		{
			return KeyStatus.Suspended;
		}

		if (properties.ExpiresOn.HasValue && properties.ExpiresOn.Value <= DateTimeOffset.UtcNow)
		{
			return KeyStatus.DecryptOnly;
		}

		// Check if there's a newer version (this would make current version decrypt-only) For simplicity, we assume the latest version is
		// always active
		return KeyStatus.Active;
	}

	private void InvalidateCache(string keyId, List<KeyProperties> versions)
	{
		InvalidateCache(keyId);

		foreach (var properties in versions)
		{
			_cache.Remove(GetCacheKey(keyId, ExtractVersionNumber(properties)));
		}
	}

	private static void AddMintedKeyOperations(CreateRsaKeyOptions createOptions)
	{
		foreach (var operation in MintedKeyOperations)
		{
			createOptions.KeyOperations.Add(operation);
		}
	}

	/// <summary>
	/// Looks in the key's version listing for the version a refused read was about, and returns it only when
	/// it is disabled.
	/// </summary>
	/// <param name="keyName">The vault key name.</param>
	/// <param name="versionId">
	/// The opaque version identifier the read named, or <see langword="null"/> when the read was for the
	/// current version, in which case the most recently created version is the one examined.
	/// </param>
	/// <param name="cancellationToken">A token to cancel the operation.</param>
	/// <returns>
	/// The disabled version's properties; <see langword="null"/> when the key has no version listing (it does
	/// not exist, or is soft-deleted) or the version in question is not disabled.
	/// </returns>
	/// <remarks>
	/// <para>
	/// Suspending a key disables it, and a read of a disabled key may be refused. Which status the service
	/// refuses with is UNVERIFIED: its documentation says a disabled key cannot be fetched and does not say how
	/// the refusal is reported. So callers reach this on either a not-found or a forbidden answer, and this
	/// decides from the listing, which does report a disabled version, rather than from the status or the
	/// error text. That is safe whichever way the service behaves: if it returns a disabled key normally this
	/// is never reached, and if it refuses, a key that exists and is disabled is not mistaken for no key.
	/// </para>
	/// <para>
	/// Called only after a read was refused, never on a successful one, so it adds no request to the ordinary
	/// path. A failure of the listing itself other than not-found propagates: a credential that may not list
	/// versions cannot establish the answer, and saying "no such key" on its behalf would be a guess.
	/// </para>
	/// </remarks>
	private async Task<KeyProperties?> FindDisabledVersionAsync(string keyName, string? versionId, CancellationToken cancellationToken) =>
		FindDisabledVersion(await AzureKeyVersions.ListNewestFirstAsync(_keyClient, keyName, cancellationToken).ConfigureAwait(false), versionId);

	private static KeyProperties? FindDisabledVersion(List<KeyProperties>? versions, string? versionId)
	{
		if (versions is null)
		{
			return null;
		}

		// No identifier means the read was for the current version, which is the newest.
		var candidate = versionId is null ? versions[0] : null;

		for (var i = 0; candidate is null && i < versions.Count; i++)
		{
			if (string.Equals(versions[i].Version, versionId, StringComparison.Ordinal))
			{
				candidate = versions[i];
			}
		}

		return candidate is { Enabled: false } ? candidate : null;
	}

	private string GetKeyName(string keyId) => $"{_options.KeyNamePrefix}{keyId}";

	private async Task<DeletedKey?> GetDeletedKeyOrNullAsync(string keyName, CancellationToken cancellationToken)
	{
		try
		{
			return (await _keyClient.GetDeletedKeyAsync(keyName, cancellationToken).ConfigureAwait(false)).Value;
		}
		catch (RequestFailedException ex) when (ex.Status == 404)
		{
			return null;
		}
	}

	/// <summary>
	/// Purges a soft-deleted key. Returns <see langword="true"/> only when the vault accepted the purge. Every
	/// refusal or failure -- purge protection, a missing purge permission, anything else -- returns
	/// <see langword="false"/>, so the caller reports the key as scheduled rather than destroyed.
	/// </summary>
	private async Task<bool> TryPurgeDeletedKeyAsync(string keyName, string keyId, CancellationToken cancellationToken)
	{
		try
		{
			_ = await _keyClient.PurgeDeletedKeyAsync(keyName, cancellationToken).ConfigureAwait(false);
			LogKeyPurged(keyId);
			return true;
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			throw;
		}
#pragma warning disable CA1031 // Any purge failure must degrade to "scheduled", never to "destroyed" or to a thrown erasure.
		catch (Exception ex)
#pragma warning restore CA1031
		{
			LogKeyPurgeRefused(keyId, ex);
			return false;
		}
	}

	private string GetCacheKey(string keyId, int? version = null) =>
		version.HasValue ? $"akv:{keyId}:v{version}" : $"akv:{keyId}:latest";

	private void CacheMetadata(string cacheKey, KeyMetadata metadata) =>
		_cache.Set(cacheKey, metadata, _options.MetadataCacheDuration);

	private void InvalidateCache(string keyId)
	{
		// Remove all cached versions for this key IMemoryCache doesn't support pattern removal, so we rely on expiration
		_cache.Remove(GetCacheKey(keyId));
		_cache.Remove($"active:default");
	}

	// A key read by name is its current version, which is what every caller of this overload has in hand.
	private KeyMetadata MapToKeyMetadata(string keyId, KeyVaultKey key, int? overrideVersion = null) =>
		MapPropertiesToKeyMetadata(keyId, key.Properties, key.KeyType, isCurrent: true, overrideVersion);

	/// <summary>
	/// Builds metadata from a version's properties. <paramref name="keyType"/> is <see langword="null"/> when
	/// only the properties are in hand -- a disabled version read from the version listing, which carries no
	/// key material and no key type.
	/// </summary>
	/// <remarks>
	/// <c>isCurrent</c> says whether the version described is the current one. Only the current version is
	/// usable for encryption; an earlier version that would otherwise read as active is reported decrypt-only.
	/// </remarks>
	private KeyMetadata MapPropertiesToKeyMetadata(
		string keyId, KeyProperties properties, KeyType? keyType, bool isCurrent, int? overrideVersion = null)
	{
		var status = DetermineKeyStatus(properties);
		if (!isCurrent && status == KeyStatus.Active)
		{
			status = KeyStatus.DecryptOnly;
		}
		var version = overrideVersion ?? ExtractVersionNumber(properties);

		// Extract purpose from tags
		string? purpose = null;
		if (properties.Tags.TryGetValue("excalibur:purpose", out var purposeTag))
		{
			purpose = purposeTag;
		}

		// Determine algorithm from tags or key type
		var algorithm = DispatchEncryptionAlgorithm.Aes256Gcm;
		if (properties.Tags.TryGetValue("excalibur:algorithm", out var algoTag) &&
			Enum.TryParse<DispatchEncryptionAlgorithm>(algoTag, out var parsedAlgo))
		{
			algorithm = parsedAlgo;
		}

		// Check for FIPS compliance (HSM-backed keys are FIPS compliant)
		// An unknown key type is reported as not compliant rather than assumed compliant, and does not raise
		// the tier warning, which would be a statement about a key type nobody read.
		var isFipsCompliant = keyType == KeyType.RsaHsm ||
							  keyType == KeyType.EcHsm ||
							  keyType == KeyType.OctHsm;

		// Log warning for Standard tier in production
		if (_options.WarnOnStandardTierInProduction && keyType is not null && !isFipsCompliant)
		{
			LogStandardTierWarning(keyId);
		}

		return new KeyMetadata
		{
			KeyId = keyId,
			Version = version,

			// THE GENERATION IS OURS, AND IT IDENTIFIES THE LINEAGE RATHER THAN THE VERSION.
			//
			// Key Vault's opaque version id was used here, and it is correct on ONE axis and wrong on the
			// other. Correct: a delete takes the key with every version it holds, and a key created again at
			// the same name gets entirely new opaque versions, so a version id from before an erasure never
			// names material that exists afterwards. Wrong: a ROTATION also mints a new opaque version, so the
			// identifier moved WITHIN one lineage -- and an erasure records the generation it finds now, which
			// is the post-rotation one. Every envelope written before that rotation then names a generation no
			// ledger row will ever hold, and its read fails permanently with no repair available, because the
			// material is gone and the identifier that would have recorded it is unreadable.
			//
			// So the value is minted once per lineage and carried across rotations. An absent tag is reported
			// as absent rather than invented: a key this provider did not provision has no lineage identity we
			// can honestly state, and the read path refuses such an envelope instead of tombstoning it.
			// PARSED, never trusted as-is. A tag is consumer-writable, so a hand-edited or legacy value that is
			// not a generation must read as ABSENT rather than becoming one: the ledger keys on this value, and
			// a value nothing minted could collide with another subject's.
			Generation = properties.Tags.TryGetValue(GenerationTag, out var generationTag)
				&& KeyGeneration.TryParse(generationTag, out var parsedGeneration)
					? parsedGeneration
					: null,

			Status = status,
			Algorithm = algorithm,
			// REPORTED, NOT FABRICATED. Substituting the local clock makes a key of unknown age sort as the
			// newest, and the active-key resolution below orders by this field -- so an invented instant does
			// not degrade the choice, it inverts it. The absence is passed through instead, and the ordering
			// sorts an undated key oldest.
			CreatedAt = properties.CreatedOn,
			ExpiresAt = properties.ExpiresOn,
			LastRotatedAt = properties.UpdatedOn,
			Purpose = purpose,
			IsFipsCompliant = isFipsCompliant
		};
	}

	[LoggerMessage(AzureKeyVaultEventId.ProviderInitialized, LogLevel.Information,
		"AzureKeyVaultProvider initialized for vault {VaultUri}")]
	private partial void LogProviderInitialized(Uri vaultUri);

	[LoggerMessage(AzureKeyVaultEventId.KeyNotFound, LogLevel.Debug,
		"Key {KeyId} not found in Azure Key Vault")]
	private partial void LogKeyNotFound(string keyId);

	[LoggerMessage(AzureKeyVaultEventId.KeyVersionNotFound, LogLevel.Debug,
		"Key {KeyId} version {Version} not found")]
	private partial void LogKeyVersionNotFound(string keyId, int version);

	[LoggerMessage(AzureKeyVaultEventId.KeyRotated, LogLevel.Information,
		"Rotated Azure Key Vault key {KeyId} to version {Version}")]
	private partial void LogKeyRotated(string keyId, string? version);

	[LoggerMessage(AzureKeyVaultEventId.KeyCreated, LogLevel.Information,
		"Created new Azure Key Vault key {KeyId}")]
	private partial void LogKeyCreated(string keyId);

	[LoggerMessage(AzureKeyVaultEventId.KeyRotationFailed, LogLevel.Error,
		"Failed to rotate key {KeyId} in Azure Key Vault")]
	private partial void LogKeyRotationFailed(Exception exception, string keyId);

	[LoggerMessage(AzureKeyVaultEventId.KeyRotationUnexpectedError, LogLevel.Error,
		"Unexpected error rotating key {KeyId}")]
	private partial void LogKeyRotationUnexpectedError(Exception exception, string keyId);

	[LoggerMessage(AzureKeyVaultEventId.KeyScheduledForDeletion, LogLevel.Warning,
		"Scheduled Azure Key Vault key {KeyId} for deletion (crypto-shredding). Recoverable during soft-delete period.")]
	private partial void LogKeyScheduledForDeletion(string keyId);

	[LoggerMessage(AzureKeyVaultEventId.KeyPurged, LogLevel.Warning,
		"Purged Azure Key Vault key {KeyId}; its material is irrecoverable")]
	private partial void LogKeyPurged(string keyId);

	[LoggerMessage(AzureKeyVaultEventId.KeyPurgeRefused, LogLevel.Warning,
		"Azure Key Vault did not purge deleted key {KeyId} (purge protection, or no purge permission); it stays recoverable until the vault purges it")]
	private partial void LogKeyPurgeRefused(string keyId, Exception exception);

	[LoggerMessage(AzureKeyVaultEventId.KeyNotFoundForDeletion, LogLevel.Warning,
		"Key {KeyId} not found for deletion")]
	private partial void LogKeyNotFoundForDeletion(string keyId);

	[LoggerMessage(AzureKeyVaultEventId.KeySuspended, LogLevel.Warning,
		"Suspended Azure Key Vault key {KeyId}: {Reason}")]
	private partial void LogKeySuspended(string keyId, string reason);

	[LoggerMessage(AzureKeyVaultEventId.KeyNotFoundForSuspension, LogLevel.Warning,
		"Key {KeyId} not found for suspension")]
	private partial void LogKeyNotFoundForSuspension(string keyId);

	[LoggerMessage(AzureKeyVaultEventId.KeyReactivated, LogLevel.Information,
		"Reactivated Azure Key Vault key {KeyId}")]
	private partial void LogKeyReactivated(string keyId);

	[LoggerMessage(AzureKeyVaultEventId.KeyNotFoundForReactivation, LogLevel.Warning,
		"Key {KeyId} not found for reactivation")]
	private partial void LogKeyNotFoundForReactivation(string keyId);

	[LoggerMessage(AzureKeyVaultEventId.ProviderDisposed, LogLevel.Debug,
		"AzureKeyVaultProvider disposed")]
	private partial void LogProviderDisposed();

	[LoggerMessage(AzureKeyVaultEventId.StandardTierWarning, LogLevel.Warning,
		"Key {KeyId} is using software-protected keys (Standard tier). Consider using HSM-backed keys (Premium tier) for production compliance workloads.")]
	private partial void LogStandardTierWarning(string keyId);
}
