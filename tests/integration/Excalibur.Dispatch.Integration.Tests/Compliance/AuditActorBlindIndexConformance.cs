// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text;

using Excalibur.AuditLogging;
using Excalibur.AuditLogging.Encryption;
using Excalibur.Compliance;
using Excalibur.Compliance.Encryption;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Excalibur.Dispatch.Integration.Tests.Compliance;

/// <summary>
/// The actor blind index, on each relational audit store's SHIPPED schema and REAL database, resolved through the
/// production registration with field encryption at its defaults (actor id and IP address encrypted).
/// </summary>
/// <remarks>
/// RED inputs: the pre-index schema (ActorId 256, IpAddress 45) fails the encrypted write with a truncation error;
/// a decorator that still refuses an actor filter throws <see cref="NotSupportedException"/>; a store that filters
/// on the stored (randomized) ActorId instead of the hash returns nothing; a hash that ignores the actor finds the
/// other actor's rows. Each arm pairs the lookup that must find (liveness) with the one that must not (safety).
/// </remarks>
public abstract class AuditActorBlindIndexConformance : IAsyncLifetime
{
	private const string LongIpv6 = "ffff:ffff:ffff:ffff:ffff:ffff:255.255.255.255";

	private InMemoryKeyManagementProvider? _keys;
	private AesGcmEncryptionProvider? _encryption;

	/// <summary>Gets the connection string of the database this test class owns.</summary>
	protected string ConnectionString { get; private set; } = string.Empty;

	/// <summary>Fails when the container is absent: these arms are never skipped.</summary>
	protected abstract void AssertInfrastructureAvailable();

	/// <summary>Creates a fresh, empty database and returns its connection string.</summary>
	protected abstract Task<string> CreateDatabaseAsync();

	/// <summary>Applies the shipped audit schema script, as a consumer does.</summary>
	protected abstract Task ApplyShippedSchemaAsync();

	/// <summary>Creates the audit table as the previous shipped script created it, before the actor index.</summary>
	protected abstract Task ApplyPreIndexSchemaAsync();

	/// <summary>Inserts a row the way the previous store wrote it: plaintext actor, no index column.</summary>
	protected abstract Task InsertPreIndexRowAsync(string eventId, string actorId);

	/// <summary>Reads a row's stored actor id and actor index straight from the table.</summary>
	protected abstract Task<(string ActorId, byte[]? ActorIdHash)> ReadStoredActorAsync(string eventId);

	/// <summary>Reads the id of the signing key a row's actor index was computed under.</summary>
	protected abstract Task<string?> ReadStoredActorKeyIdAsync(string eventId);

	/// <summary>Removes a row's actor index, as a row written before the index existed carries none.</summary>
	protected abstract Task ClearActorIndexAsync(string eventId);

	/// <summary>Registers the provider's audit store against <see cref="ConnectionString"/>.</summary>
	protected abstract void AddStore(IServiceCollection services);

	/// <inheritdoc />
	public async ValueTask InitializeAsync()
	{
		AssertInfrastructureAvailable();
		ConnectionString = await CreateDatabaseAsync().ConfigureAwait(false);

		_keys = new InMemoryKeyManagementProvider(NullLogger<InMemoryKeyManagementProvider>.Instance);
		_ = await _keys.RotateKeyAsync(
				"audit-index-key", EncryptionAlgorithm.Aes256Gcm, new AuditEncryptionOptions().EncryptionPurpose,
				expiresAt: null, CancellationToken.None)
			.ConfigureAwait(false);
		_encryption = new AesGcmEncryptionProvider(_keys, NullLogger<AesGcmEncryptionProvider>.Instance);
	}

	/// <inheritdoc />
	public ValueTask DisposeAsync()
	{
		_encryption?.Dispose();
		_keys?.Dispose();
		return ValueTask.CompletedTask;
	}

	[Fact]
	public async Task Store_an_encrypted_record_and_find_it_by_actor_on_the_shipped_schema()
	{
		await ApplyShippedSchemaAsync().ConfigureAwait(false);
		await using var provider = BuildProvider(encrypted: true);
		var store = provider.GetRequiredService<IAuditStore>();
		_ = store.ShouldBeOfType<EncryptingAuditEventStore>("the premise: default encryption sits in front of the store");

		_ = await store.StoreAsync(NewEvent("idx-alice-1", "alice@example.com"), CancellationToken.None).ConfigureAwait(false);
		_ = await store.StoreAsync(NewEvent("idx-alice-2", "alice@example.com"), CancellationToken.None).ConfigureAwait(false);
		_ = await store.StoreAsync(NewEvent("idx-bob-1", "bob@example.com"), CancellationToken.None).ConfigureAwait(false);

		var alice = await store.QueryAsync(new AuditQuery { ActorId = "alice@example.com" }, CancellationToken.None).ConfigureAwait(false);
		alice.Records.Select(r => r.EventId).OrderBy(id => id, StringComparer.Ordinal)
			.ToArray().ShouldBe(new[] { "idx-alice-1", "idx-alice-2" }, "liveness: an actor lookup finds that actor's encrypted records");
		alice.Records.ShouldAllBe(r => r.ActorId == "alice@example.com" && r.IpAddress == LongIpv6, "the records read back in the clear");

		var bob = await store.QueryAsync(new AuditQuery { ActorId = "bob@example.com" }, CancellationToken.None).ConfigureAwait(false);
		bob.Records.Select(r => r.EventId).ToArray().ShouldBe(new[] { "idx-bob-1" }, "safety: the lookup does not return another actor's records");

		(await store.CountAsync(new AuditQuery { ActorId = "alice@example.com" }, CancellationToken.None).ConfigureAwait(false))
			.ShouldBe(2, "a count by actor goes through the same index");
		(await store.QueryAsync(new AuditQuery { ActorId = "carol@example.com" }, CancellationToken.None).ConfigureAwait(false))
			.Records.ShouldBeEmpty("an actor with no records finds none");

		var stored = await ReadStoredActorAsync("idx-alice-1").ConfigureAwait(false);
		stored.ActorId.ShouldNotContain("alice", Case.Insensitive, "the actor id is encrypted at rest");
		stored.ActorIdHash.ShouldNotBeNull().Length.ShouldBe(32, "the indexed column holds an HMAC-SHA256");
		(await ReadStoredActorAsync("idx-alice-2").ConfigureAwait(false)).ActorIdHash.ShouldBe(
			stored.ActorIdHash, "one actor in one tenant has one index value, however its ciphertext varies");
	}

	[Fact]
	public async Task Keep_reading_a_record_written_before_the_index_and_upgrade_the_schema_in_place()
	{
		await ApplyPreIndexSchemaAsync().ConfigureAwait(false);
		await InsertPreIndexRowAsync("idx-legacy-1", "legacy-actor").ConfigureAwait(false);

		await ApplyShippedSchemaAsync().ConfigureAwait(false);
		await ApplyShippedSchemaAsync().ConfigureAwait(false); // idempotent: a second run changes nothing and fails nothing

		await using (var plain = BuildProvider(encrypted: false))
		{
			var store = plain.GetRequiredService<IAuditStore>();
			(await store.GetByIdAsync("idx-legacy-1", CancellationToken.None).ConfigureAwait(false))
				.ShouldNotBeNull().ActorId.ShouldBe("legacy-actor", "a record written before the migration still reads");
			(await store.QueryAsync(new AuditQuery { ActorId = "legacy-actor" }, CancellationToken.None).ConfigureAwait(false))
				.Records.Select(r => r.EventId).ToArray().ShouldBe(new[] { "idx-legacy-1" }, "a pre-index record is still found by its actor");
			(await store.QueryAsync(new AuditQuery { ActorId = "someone-else" }, CancellationToken.None).ConfigureAwait(false))
				.Records.ShouldBeEmpty("and not by another actor");

			var reindexed = await store.GetService(typeof(IAuditActorIndexMaintenance)).ShouldBeAssignableTo<IAuditActorIndexMaintenance>()!
				.ReindexActorsAsync(CancellationToken.None).ConfigureAwait(false);
			reindexed.ShouldBe(1, "the pre-index record is indexed from its plaintext actor id");
			(await ReadStoredActorAsync("idx-legacy-1").ConfigureAwait(false)).ActorIdHash.ShouldNotBeNull();
			(await store.QueryAsync(new AuditQuery { ActorId = "legacy-actor" }, CancellationToken.None).ConfigureAwait(false))
				.Records.Select(r => r.EventId).ToArray().ShouldBe(new[] { "idx-legacy-1" }, "and is found through the index once indexed");

			_ = await store.StoreAsync(NewEvent("idx-plain-1", "legacy-actor"), CancellationToken.None).ConfigureAwait(false);
			(await ReadStoredActorAsync("idx-plain-1").ConfigureAwait(false)).ActorIdHash.ShouldNotBeNull(
				"a record written without encryption is indexed too, so every lookup can go through the index");
			(await store.QueryAsync(new AuditQuery { ActorId = "legacy-actor" }, CancellationToken.None).ConfigureAwait(false))
				.Records.Count.ShouldBe(2, "the pre-index record and the indexed one are both found");
		}

		await using var encryptedProvider = BuildProvider(encrypted: true);
		var encryptedStore = encryptedProvider.GetRequiredService<IAuditStore>();
		_ = await encryptedStore.StoreAsync(NewEvent("idx-upgraded-1", "dave@example.com"), CancellationToken.None).ConfigureAwait(false);
		(await encryptedStore.QueryAsync(new AuditQuery { ActorId = "dave@example.com" }, CancellationToken.None).ConfigureAwait(false))
			.Records.Select(r => r.EventId).ToArray().ShouldBe(new[] { "idx-upgraded-1" }, "an encrypted write succeeds on the upgraded schema");
	}

	/// <summary>
	/// A record indexed before a signing-key rotation is still found after it: the lookup hashes under every key
	/// the rows name. RED input: a lookup that hashes under the current key only, which finds the newer record
	/// alone.
	/// </summary>
	[Fact]
	public async Task Find_an_actor_on_both_sides_of_a_signing_key_rotation()
	{
		await ApplyShippedSchemaAsync().ConfigureAwait(false);
		var keys = new RotatingSigningKeys("k1");
		await using var provider = BuildProvider(encrypted: true, keys);
		var store = provider.GetRequiredService<IAuditStore>();

		_ = await store.StoreAsync(NewEvent("rot-alice-1", "alice@example.com"), CancellationToken.None).ConfigureAwait(false);
		keys.RotateTo("k2");
		_ = await store.StoreAsync(NewEvent("rot-alice-2", "alice@example.com"), CancellationToken.None).ConfigureAwait(false);
		_ = await store.StoreAsync(NewEvent("rot-bob-1", "bob@example.com"), CancellationToken.None).ConfigureAwait(false);

		(await ReadStoredActorKeyIdAsync("rot-alice-1").ConfigureAwait(false)).ShouldBe("k1");
		(await ReadStoredActorKeyIdAsync("rot-alice-2").ConfigureAwait(false)).ShouldBe("k2", "the premise: a rotation happened between the writes");

		var alice = await store.QueryAsync(new AuditQuery { ActorId = "alice@example.com" }, CancellationToken.None).ConfigureAwait(false);
		alice.Records.Select(r => r.EventId).OrderBy(id => id, StringComparer.Ordinal).ToArray()
			.ShouldBe(new[] { "rot-alice-1", "rot-alice-2" }, "liveness: the record indexed under the earlier key is found too");
		(await store.CountAsync(new AuditQuery { ActorId = "alice@example.com" }, CancellationToken.None).ConfigureAwait(false))
			.ShouldBe(2);
		(await store.QueryAsync(new AuditQuery { ActorId = "bob@example.com" }, CancellationToken.None).ConfigureAwait(false))
			.Records.Select(r => r.EventId).ToArray().ShouldBe(new[] { "rot-bob-1" }, "safety: and another actor's are not");
	}

	/// <summary>
	/// When a key that indexed stored records is no longer held, an actor lookup is refused rather than answered
	/// without those records.
	/// </summary>
	[Fact]
	public async Task Refuse_an_actor_lookup_when_a_key_that_indexed_records_is_gone()
	{
		await ApplyShippedSchemaAsync().ConfigureAwait(false);
		var keys = new RotatingSigningKeys("k1");
		await using var provider = BuildProvider(encrypted: true, keys);
		var store = provider.GetRequiredService<IAuditStore>();
		_ = await store.StoreAsync(NewEvent("gone-alice-1", "alice@example.com"), CancellationToken.None).ConfigureAwait(false);
		keys.RotateTo("k2");
		_ = await store.StoreAsync(NewEvent("gone-alice-2", "alice@example.com"), CancellationToken.None).ConfigureAwait(false);
		keys.Forget("k1");

		var refused = await Should.ThrowAsync<InvalidOperationException>(
			() => store.QueryAsync(new AuditQuery { ActorId = "alice@example.com" }, CancellationToken.None)).ConfigureAwait(false);
		refused.Message.ShouldContain("'k1'");
		_ = await Should.ThrowAsync<InvalidOperationException>(
			() => store.CountAsync(new AuditQuery { ActorId = "alice@example.com" }, CancellationToken.None)).ConfigureAwait(false);

		(await store.GetByIdAsync("gone-alice-2", CancellationToken.None).ConfigureAwait(false))
			.ShouldNotBeNull("liveness: reads that do not filter by actor are unaffected");
	}

	/// <summary>
	/// A record whose actor id is encrypted and which carries no index (written before the index existed) cannot be
	/// matched, so an actor lookup is refused until the re-index operation has indexed it; afterwards it is found.
	/// </summary>
	[Fact]
	public async Task Refuse_an_actor_lookup_over_unindexed_encrypted_records_until_they_are_reindexed()
	{
		await ApplyShippedSchemaAsync().ConfigureAwait(false);
		await using var provider = BuildProvider(encrypted: true);
		var store = provider.GetRequiredService<IAuditStore>();
		_ = await store.StoreAsync(NewEvent("unidx-alice-1", "alice@example.com"), CancellationToken.None).ConfigureAwait(false);
		_ = await store.StoreAsync(NewEvent("unidx-bob-1", "bob@example.com"), CancellationToken.None).ConfigureAwait(false);
		await ClearActorIndexAsync("unidx-alice-1").ConfigureAwait(false);

		var refused = await Should.ThrowAsync<InvalidOperationException>(
			() => store.QueryAsync(new AuditQuery { ActorId = "alice@example.com" }, CancellationToken.None)).ConfigureAwait(false);
		refused.Message.ShouldContain(nameof(IAuditActorIndexMaintenance.ReindexActorsAsync));

		var maintenance = store.GetService(typeof(IAuditActorIndexMaintenance)).ShouldBeAssignableTo<IAuditActorIndexMaintenance>()!;
		(await maintenance.ReindexActorsAsync(CancellationToken.None).ConfigureAwait(false)).ShouldBe(1);
		var stored = await ReadStoredActorAsync("unidx-alice-1").ConfigureAwait(false);
		stored.ActorIdHash.ShouldNotBeNull("the record is indexed");
		stored.ActorId.ShouldNotContain("alice", Case.Insensitive, "from its decrypted actor id, not by rewriting it in the clear");

		(await store.QueryAsync(new AuditQuery { ActorId = "alice@example.com" }, CancellationToken.None).ConfigureAwait(false))
			.Records.Select(r => r.EventId).ToArray().ShouldBe(new[] { "unidx-alice-1" }, "liveness: found once indexed, and not bob's");
		(await maintenance.ReindexActorsAsync(CancellationToken.None).ConfigureAwait(false)).ShouldBe(0, "nothing is left to index");
	}

	private static AuditEvent NewEvent(string id, string actorId) => new()
	{
		EventId = id,
		EventType = AuditEventType.DataAccess,
		Action = "read",
		Outcome = AuditOutcome.Success,
		Timestamp = DateTimeOffset.UtcNow,
		ActorId = actorId,
		IpAddress = LongIpv6,
	};

	private ServiceProvider BuildProvider(bool encrypted, IAuditSigningKeyProvider? keys = null)
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddSingleton<IOptions<AuditIntegrityOptions>>(Microsoft.Extensions.Options.Options.Create(
			new AuditIntegrityOptions { SigningKey = Encoding.UTF8.GetBytes("blind-index-test-signing-key-0123456789"), KeyId = "test" }));
		if (keys is not null)
		{
			_ = services.AddSingleton(keys); // registered first, so the integrity registration's TryAdd keeps it
		}

		AddStore(services);
		if (encrypted)
		{
			_ = services.AddSingleton<IEncryptionProvider>(_encryption!);
			_ = services.UseAuditLogEncryption();
		}

		return services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
	}

	/// <summary>A signing-key provider that rotates and keeps its earlier keys, as a key vault does.</summary>
	private sealed class RotatingSigningKeys(string initialKeyId) : IAuditSigningKeyProvider
	{
		private readonly Dictionary<string, byte[]> _keys = new(StringComparer.Ordinal) { [initialKeyId] = NewKey() };
		private string _current = initialKeyId;

		public void RotateTo(string keyId)
		{
			_keys[keyId] = NewKey();
			_current = keyId;
		}

		public void Forget(string keyId) => _keys.Remove(keyId);

		public ValueTask<(string KeyId, byte[] Key)> GetCurrentSigningKeyAsync(CancellationToken cancellationToken) =>
			ValueTask.FromResult((_current, _keys[_current]));

		public ValueTask<byte[]?> GetSigningKeyAsync(string keyId, CancellationToken cancellationToken) =>
			ValueTask.FromResult(_keys.TryGetValue(keyId, out var key) ? key : null);

		private static byte[] NewKey() => System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
	}
}
