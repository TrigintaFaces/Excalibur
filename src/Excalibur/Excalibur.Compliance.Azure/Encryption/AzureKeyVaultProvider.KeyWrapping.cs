// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Azure;
using Azure.Security.KeyVault.Keys;
using Azure.Security.KeyVault.Keys.Cryptography;

namespace Excalibur.Compliance.Azure;

/// <summary>
/// Envelope key wrapping for <see cref="AzureKeyVaultProvider"/>.
/// </summary>
/// <remarks>
/// <para>
/// Key Vault does not store AES keys, and it does not export key material at all. This provider therefore
/// creates RSA keys and uses them to wrap and unwrap the symmetric data keys that actually encrypt
/// payloads. Every wrap and unwrap executes inside the vault; the RSA private key never leaves it, and is
/// HSM-protected on the Premium tier.
/// </para>
/// <para>
/// This is what makes Key Vault usable as a production key source: the encryption provider never needs
/// the vault to hand over key bytes, which it would refuse to do.
/// </para>
/// </remarks>
public sealed partial class AzureKeyVaultProvider : IKeyWrappingProvider
{
	private const string WrapAlgorithmName = "RSA-OAEP-256";

	/// <inheritdoc />
	public async Task<WrappedDataKey> WrapDataKeyAsync(
		string keyId,
		int version,
		byte[] dataKey,
		CancellationToken cancellationToken)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		ArgumentException.ThrowIfNullOrEmpty(keyId);
		ArgumentNullException.ThrowIfNull(dataKey);

		if (dataKey.Length == 0)
		{
			throw new ArgumentException("The data key cannot be empty.", nameof(dataKey));
		}

		await _rateLimitSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			var keyName = GetKeyName(keyId);

			// THE VERSION THE CALLER RESOLVED, never whichever is current now. The encryption provider binds the
			// number into the envelope and the associated data; wrapping under the current version instead let a
			// rotation between the two steps, or an explicitly requested older version, produce an envelope whose
			// number names one version while its URI names another.
			var versionId = await ResolveVersionIdAsync(keyId, keyName, version, cancellationToken).ConfigureAwait(false)
				?? throw new EncryptionException($"Key '{keyId}' has no version {version} to wrap under.")
				{
					ErrorCode = EncryptionErrorCode.KeyNotFound
				};
			var response = await _keyClient.GetKeyAsync(keyName, versionId, cancellationToken)
				.ConfigureAwait(false);

			// The versioned key URI, captured at wrap time. Recording it is what lets a later unwrap reach
			// the exact key version that performed this wrap rather than whichever version is current then,
			// so rotating the key does not strand data the previous version protected.
			var versionedKeyId = response.Value.Id;

			var client = GetWrapClient(versionedKeyId);

			var result = await client
				.WrapKeyAsync(KeyWrapAlgorithm.RsaOaep256, dataKey, cancellationToken)
				.ConfigureAwait(false);

			return new WrappedDataKey
			{
				CiphertextBlob = result.EncryptedKey,
				WrappingKeyId = versionedKeyId.ToString(),
				Algorithm = WrapAlgorithmName
			};
		}
		catch (Exception ex) when (ex is not OperationCanceledException and not EncryptionException)
		{
			throw new EncryptionException($"Azure Key Vault could not wrap the data key for '{keyId}'.", ex)
			{
				ErrorCode = EncryptionErrorCode.ServiceUnavailable
			};
		}
		finally
		{
			_ = _rateLimitSemaphore.Release();
		}
	}

	/// <inheritdoc />
	public async Task<byte[]> UnwrapDataKeyAsync(
		string keyId,
		int version,
		WrappedDataKey wrappedKey,
		CancellationToken cancellationToken)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		ArgumentException.ThrowIfNullOrEmpty(keyId);
		ArgumentNullException.ThrowIfNull(wrappedKey);

		if (wrappedKey.CiphertextBlob.Length == 0)
		{
			throw new ArgumentException("The wrapped data key cannot be empty.", nameof(wrappedKey));
		}

		await _rateLimitSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			// Prefer the exact key version recorded at wrap time. Falling back to the current version is
			// only correct for data wrapped before rotation, and it is better to attempt it than to fail
			// outright -- but an unwrap under the wrong version fails in the vault rather than silently
			// producing a wrong key, so this cannot return a substituted key either way.
			CryptographyClient client;
			if (!string.IsNullOrEmpty(wrappedKey.WrappingKeyId))
			{
				client = GetWrapClient(TrustedWrappingKey(keyId, wrappedKey.WrappingKeyId));
			}
			else
			{
				var keyName = GetKeyName(keyId);
				var response = await _keyClient.GetKeyAsync(keyName, cancellationToken: cancellationToken)
					.ConfigureAwait(false);
				client = GetWrapClient(response.Value.Id);
			}

			var result = await client
				.UnwrapKeyAsync(KeyWrapAlgorithm.RsaOaep256, wrappedKey.CiphertextBlob, cancellationToken)
				.ConfigureAwait(false);

			return result.Key;
		}
		catch (Exception ex) when (ex is not OperationCanceledException and not EncryptionException)
		{
			throw new EncryptionException($"Azure Key Vault could not unwrap the data key for '{keyId}'.", ex)
			{
				ErrorCode = EncryptionErrorCode.ServiceUnavailable
			};
		}
		finally
		{
			_ = _rateLimitSemaphore.Release();
		}
	}

	/// <inheritdoc />
	/// <remarks>
	/// Key Vault names versions with opaque identifiers, and the integer this provider reports for one is derived
	/// and need not be unique among a key's versions. The versioned key URI a wrap recorded is unique, so a decrypt
	/// resolves the version through it and never has to choose between versions that share a number. The URI is
	/// admitted only when it names a version of <paramref name="keyId"/> in the configured vault.
	/// </remarks>
	public async Task<KeyMetadata?> GetWrappingKeyVersionAsync(
		string keyId,
		WrappedDataKey wrappedKey,
		CancellationToken cancellationToken)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		ArgumentException.ThrowIfNullOrEmpty(keyId);
		ArgumentNullException.ThrowIfNull(wrappedKey);

		if (string.IsNullOrEmpty(wrappedKey.WrappingKeyId))
		{
			return null;
		}

		var identifier = new KeyVaultKeyIdentifier(TrustedWrappingKey(keyId, wrappedKey.WrappingKeyId));
		if (string.IsNullOrEmpty(identifier.Version))
		{
			return null;
		}

		await _rateLimitSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			var response = await _keyClient.GetKeyAsync(identifier.Name, identifier.Version, cancellationToken)
				.ConfigureAwait(false);
			return MapToKeyMetadata(keyId, response.Value);
		}
		catch (RequestFailedException ex) when (ex.Status is 404 or 403)
		{
			// A vault may refuse to return a disabled version. Suspended is not gone: reporting a suspended
			// version as no longer existing would tell the caller the material is unrecoverable when it is not.
			if (await FindDisabledVersionAsync(identifier.Name, identifier.Version, cancellationToken).ConfigureAwait(false) is { } disabled)
			{
				return MapPropertiesToKeyMetadata(keyId, disabled, keyType: null, isCurrent: true);
			}

			if (ex.Status != 404)
			{
				throw;
			}

			throw new EncryptionException(
				$"The version of '{keyId}' that wrapped this data key no longer exists in the vault.", ex)
			{
				ErrorCode = EncryptionErrorCode.KeyNotFound
			};
		}
		finally
		{
			_ = _rateLimitSemaphore.Release();
		}
	}

	private CryptographyClient GetWrapClient(Uri versionedKeyId) =>
		_wrapClients.GetOrAdd(versionedKeyId.AbsoluteUri, static (_, state) => new CryptographyClient(state.Id, state.Credential, state.Options),
			(Id: versionedKeyId, Credential: _credential, Options: _options.CryptographyClientOptions));

	/// <summary>
	/// The wrapping-key URI on a stored row is data, not configuration: it is admitted only when it names a
	/// version of the caller's key in the configured vault.
	/// </summary>
	private Uri TrustedWrappingKey(string keyId, string wrappingKeyId)
	{
		if (Uri.TryCreate(wrappingKeyId, UriKind.Absolute, out var uri) &&
			KeyVaultKeyIdentifier.TryCreate(uri, out var identifier) &&
			Uri.Compare(identifier.VaultUri, _options.VaultUri, UriComponents.SchemeAndServer, UriFormat.Unescaped,
				StringComparison.OrdinalIgnoreCase) == 0 &&
			string.Equals(identifier.Name, GetKeyName(keyId), StringComparison.OrdinalIgnoreCase))
		{
			return uri;
		}

		throw new EncryptionException(
			$"The stored wrapping key for '{keyId}' is not a version of that key in the configured vault; the unwrap was refused.")
		{
			ErrorCode = EncryptionErrorCode.AccessDenied
		};
	}
}
