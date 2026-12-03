// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

using Azure;
using Azure.Security.KeyVault.Keys;

namespace Excalibur.Compliance.Azure;

/// <summary>
/// Numbers the versions of a Key Vault key, and reads their listing in the one order the provider needs it:
/// newest first, so the first entry is the current version.
/// </summary>
internal static class AzureKeyVersions
{
	/// <summary>
	/// The tag on a version naming the identifier of the version it replaced. It is written in the request
	/// that creates a version by rotation, and is what tells the newer of two versions the vault stamped with
	/// the same second.
	/// </summary>
	public const string SupersedesTag = "excalibur:supersedes";

	/// <summary>
	/// The number a version identifier maps to: the low 31 bits of the SHA-256 of the identifier's UTF-8 bytes,
	/// exactly as the service returned it, read as a big-endian integer; zero is replaced by one.
	/// </summary>
	/// <param name="versionId">The Key Vault version identifier.</param>
	/// <returns>A positive number, the same for the same identifier in every process.</returns>
	public static int NumberOf(string versionId)
	{
		Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
		_ = SHA256.HashData(Encoding.UTF8.GetBytes(versionId), hash);

		var number = (int)(BinaryPrimitives.ReadUInt32BigEndian(hash[^4..]) & 0x7FFF_FFFF);
		return number == 0 ? 1 : number;
	}

	/// <summary>
	/// Lists a key's versions, newest first, or returns <see langword="null"/> when the key has no version
	/// listing: it does not exist, or it is soft-deleted.
	/// </summary>
	public static async Task<List<KeyProperties>?> ListNewestFirstAsync(KeyClient keyClient, string keyName, CancellationToken cancellationToken)
	{
		var versions = new List<KeyProperties>();

		try
		{
			await foreach (var properties in keyClient.GetPropertiesOfKeyVersionsAsync(keyName, cancellationToken).ConfigureAwait(false))
			{
				// Inserted in order, newest first; versions that tie keep the order the vault listed them in.
				var index = 0;
				while (index < versions.Count && !IsNewer(properties, versions[index]))
				{
					index++;
				}

				versions.Insert(index, properties);
			}
		}
		catch (RequestFailedException ex) when (ex.Status == 404)
		{
			return null;
		}

		if (versions.Count == 0)
		{
			return null;
		}

		// The first entry must be the current version. Where the newest creation instant is shared, the
		// version that replaced another is newer than the one it replaced: move to the front the first of the
		// tied versions that no other tied version says it superseded.
		var tied = 1;
		while (tied < versions.Count && versions[tied].CreatedOn == versions[0].CreatedOn)
		{
			tied++;
		}

		for (var i = 0; tied > 1 && i < tied; i++)
		{
			var superseded = false;
			for (var j = 0; j < tied && !superseded; j++)
			{
				superseded = versions[j].Tags.TryGetValue(SupersedesTag, out var replaced)
					&& string.Equals(replaced, versions[i].Version, StringComparison.Ordinal);
			}

			if (!superseded)
			{
				var current = versions[i];
				versions.RemoveAt(i);
				versions.Insert(0, current);
				break;
			}
		}

		return versions;
	}

	/// <summary>
	/// Whether the listing leaves it open which version is current: more than one version carries the newest
	/// creation instant, and the supersedes tags do not single one of them out.
	/// </summary>
	/// <param name="versions">A listing from <see cref="ListNewestFirstAsync"/>, or null.</param>
	public static bool CurrentIsUnsettled(List<KeyProperties>? versions)
	{
		if (versions is null)
		{
			return false;
		}

		var tied = 1;
		while (tied < versions.Count && versions[tied].CreatedOn == versions[0].CreatedOn)
		{
			tied++;
		}

		var unsuperseded = 0;
		for (var i = 0; tied > 1 && i < tied; i++)
		{
			var superseded = false;
			for (var j = 0; j < tied && !superseded; j++)
			{
				superseded = versions[j].Tags.TryGetValue(SupersedesTag, out var replaced)
					&& string.Equals(replaced, versions[i].Version, StringComparison.Ordinal);
			}

			unsuperseded += superseded ? 0 : 1;
		}

		return unsuperseded > 1;
	}

	/// <summary>
	/// The size in bits of an RSA key with the given modulus, or 2048 when the key carries none. Leading zero
	/// bytes are an artefact of how a modulus is encoded and are not part of the number.
	/// </summary>
	public static int KeySizeInBits(byte[]? modulus)
	{
		var leadingZeros = 0;
		while (modulus is not null && leadingZeros < modulus.Length && modulus[leadingZeros] == 0)
		{
			leadingZeros++;
		}

		return modulus is null || modulus.Length == leadingZeros ? 2048 : (modulus.Length - leadingZeros) * 8;
	}

	// Creation instants have one-second resolution, so two versions minted back to back can tie; a tie is left
	// in the order listed here and settled for the current version by the supersedes tag, above.
	private static bool IsNewer(KeyProperties candidate, KeyProperties than) =>
		(candidate.CreatedOn ?? DateTimeOffset.MinValue) > (than.CreatedOn ?? DateTimeOffset.MinValue);
}
