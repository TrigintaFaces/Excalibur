// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Security.Cryptography;
using System.Text;

using Excalibur.Compliance;

namespace Excalibur.AuditLogging;

/// <summary>
/// Computes the searchable index of an audit record's actor: an HMAC-SHA256 of the actor id under a key derived
/// for the record's tenant, so a store can find an actor's records although the actor id itself is stored
/// encrypted with a randomized cipher.
/// </summary>
/// <remarks>
/// <para>
/// This is the blind-index pattern. Equal actor ids in one tenant under one signing key have one index value,
/// which is what makes an equality lookup possible, and that is also exactly what it reveals: anyone holding the
/// database can see that two rows share an actor, never which actor. A different tenant derives a different key,
/// so the same actor id indexes differently in each tenant.
/// </para>
/// <para>
/// The root key is the audit signing key (<see cref="IAuditSigningKeyProvider"/>), the HMAC key the relational
/// stores already require for their integrity tags. The per-tenant key is derived from it with HKDF-SHA256 under a
/// label naming this use, so the index key is never the signing key itself. Each row records the id of the
/// signing key its index was computed under, so a lookup after a rotation recomputes the index under every key
/// the rows name.
/// </para>
/// </remarks>
internal sealed class AuditActorIndex
{
	private const string DerivationLabel = "excalibur-audit-actor-index-v1\0";

	private readonly IAuditSigningKeyProvider _keys;

	/// <summary>
	/// Initializes a new instance of the <see cref="AuditActorIndex"/> class.
	/// </summary>
	/// <param name="keys">The provider of the audit signing key the index key is derived from.</param>
	public AuditActorIndex(IAuditSigningKeyProvider keys) => _keys = keys ?? throw new ArgumentNullException(nameof(keys));

	/// <summary>
	/// Computes the 32-byte index of <paramref name="actorId"/> in <paramref name="tenantId"/> under the current
	/// signing key.
	/// </summary>
	/// <param name="tenantId">The tenant term the row is stored under (the untenanted sentinel when there is none).</param>
	/// <param name="actorId">The actor id in the clear.</param>
	/// <param name="cancellationToken">A token to cancel the key lookup.</param>
	/// <returns>The id of the signing key used, and the HMAC-SHA256 of the actor id under the tenant's derived key.</returns>
	public async ValueTask<(string KeyId, byte[] Hash)> ComputeAsync(string tenantId, string actorId, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(tenantId);
		ArgumentNullException.ThrowIfNull(actorId);

		var (keyId, rootKey) = await _keys.GetCurrentSigningKeyAsync(cancellationToken).ConfigureAwait(false);
		if (rootKey is null || rootKey.Length == 0)
		{
			throw new InvalidOperationException("The audit signing key is unavailable, so the actor index cannot be computed.");
		}

		return (keyId, Hash(rootKey, tenantId, actorId));
	}

	/// <summary>
	/// Computes the index of <paramref name="actorId"/> in <paramref name="tenantId"/> under the signing key named
	/// <paramref name="keyId"/>.
	/// </summary>
	/// <returns>The index, or <see langword="null"/> when the provider no longer holds that key.</returns>
	public async ValueTask<byte[]?> ComputeUnderKeyAsync(string keyId, string tenantId, string actorId, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(keyId);
		ArgumentNullException.ThrowIfNull(tenantId);
		ArgumentNullException.ThrowIfNull(actorId);

		var rootKey = await _keys.GetSigningKeyAsync(keyId, cancellationToken).ConfigureAwait(false);
		return rootKey is null || rootKey.Length == 0 ? null : Hash(rootKey, tenantId, actorId);
	}

	/// <summary>
	/// Computes the (key id, index) pair an actor filter must match for each signing key the store's rows name.
	/// </summary>
	/// <exception cref="InvalidOperationException">
	/// A key that rows were indexed under is no longer held by the provider, so those rows could not be found and
	/// the lookup cannot be answered completely. It is refused rather than answered with the rows it can find.
	/// </exception>
	public async ValueTask<IReadOnlyList<(string KeyId, byte[] Hash)>> ComputeLookupTermsAsync(
		IReadOnlyCollection<string> indexedKeyIds, string tenantId, string actorId, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(indexedKeyIds);

		var terms = new List<(string KeyId, byte[] Hash)>(indexedKeyIds.Count);
		foreach (var keyId in indexedKeyIds)
		{
			var hash = await ComputeUnderKeyAsync(keyId, tenantId, actorId, cancellationToken).ConfigureAwait(false)
				?? throw new InvalidOperationException(
					$"An audit lookup by actor cannot be answered completely: some records were indexed under audit signing key " +
					$"'{keyId}', which the {nameof(IAuditSigningKeyProvider)} no longer returns, so those records cannot be " +
					"matched. The lookup is refused rather than answered without them. Keep every signing key that indexed " +
					$"stored records available through {nameof(IAuditSigningKeyProvider)}.{nameof(IAuditSigningKeyProvider.GetSigningKeyAsync)}.");
			terms.Add((keyId, hash));
		}

		return terms;
	}

	private static byte[] Hash(byte[] rootKey, string tenantId, string actorId)
	{
		var tenantKey = HKDF.DeriveKey(
			HashAlgorithmName.SHA256, rootKey, 32, salt: [], info: Encoding.UTF8.GetBytes(DerivationLabel + tenantId));
		try
		{
			return HMACSHA256.HashData(tenantKey, Encoding.UTF8.GetBytes(actorId));
		}
		finally
		{
			CryptographicOperations.ZeroMemory(tenantKey);
		}
	}
}

/// <summary>
/// A relational audit store that indexes the actor id it is given, so an encrypting decorator in front of it can
/// hand it the plaintext actor alongside the encrypted record, and can maintain the index of older records.
/// </summary>
/// <remarks>
/// Resolved through <see cref="IServiceProvider.GetService"/> on the store chain. A store that exposes it also
/// answers <see cref="AuditQuery.ActorId"/> through the index.
/// </remarks>
internal interface IAuditActorIndexedStore
{
	/// <summary>
	/// Stores <paramref name="auditEvent"/> as given, indexing it under <paramref name="indexedActorId"/> rather than
	/// under its (possibly encrypted) <see cref="AuditEvent.ActorId"/>.
	/// </summary>
	Task<AuditEventId> StoreAsync(AuditEvent auditEvent, string indexedActorId, CancellationToken cancellationToken);

	/// <summary>Reports whether a record in the current tenant scope carries no actor index.</summary>
	Task<bool> HasUnindexedActorsAsync(CancellationToken cancellationToken);

	/// <summary>Reads up to <paramref name="maxRecords"/> records, in any tenant, that carry no actor index.</summary>
	Task<IReadOnlyList<AuditEvent>> ReadUnindexedActorsAsync(int maxRecords, CancellationToken cancellationToken);

	/// <summary>Indexes one record under <paramref name="indexedActorId"/> and the current signing key, if it is still unindexed.</summary>
	/// <returns><see langword="true"/> when the record was indexed by this call.</returns>
	Task<bool> IndexActorAsync(AuditEvent auditEvent, string indexedActorId, CancellationToken cancellationToken);
}

/// <summary>
/// Maintains the actor index of an audit store: indexes records written before the index existed.
/// </summary>
/// <remarks>
/// <para>
/// Obtained from an audit store with <c>auditStore.GetService(typeof(IAuditActorIndexMaintenance))</c>; the SQL
/// Server and Postgres stores provide it, and behind field encryption the encrypting decorator does, decrypting
/// each actor id before it is indexed.
/// </para>
/// <para>
/// While a record without an index exists, an actor lookup over an encrypted actor id is refused, because such a
/// record cannot be matched. Run <see cref="ReindexActorsAsync"/> once after upgrading a database that holds
/// records from before the index. It covers every tenant.
/// </para>
/// </remarks>
public interface IAuditActorIndexMaintenance
{
	/// <summary>
	/// Indexes every record that carries no actor index.
	/// </summary>
	/// <param name="cancellationToken">A token to cancel the operation.</param>
	/// <returns>The number of records indexed.</returns>
	Task<int> ReindexActorsAsync(CancellationToken cancellationToken);
}

/// <summary>
/// The re-index loop shared by the stores (actor id stored in the clear) and the encrypting decorator (actor id
/// decrypted first).
/// </summary>
internal sealed class AuditActorReindexer(
	IAuditActorIndexedStore store,
	Func<AuditEvent, CancellationToken, ValueTask<string>> plaintextActorOf) : IAuditActorIndexMaintenance
{
	private const int BatchSize = 500;

	/// <inheritdoc />
	public async Task<int> ReindexActorsAsync(CancellationToken cancellationToken)
	{
		var indexed = 0;
		while (true)
		{
			var batch = await store.ReadUnindexedActorsAsync(BatchSize, cancellationToken).ConfigureAwait(false);
			if (batch.Count == 0)
			{
				return indexed;
			}

			var progressed = 0;
			foreach (var record in batch)
			{
				var actorId = await plaintextActorOf(record, cancellationToken).ConfigureAwait(false);
				if (await store.IndexActorAsync(record, actorId, cancellationToken).ConfigureAwait(false))
				{
					progressed++;
				}
			}

			if (progressed == 0)
			{
				// Every record read was already indexed by someone else, or could not be: stop rather than spin.
				return indexed;
			}

			indexed += progressed;
		}
	}
}
