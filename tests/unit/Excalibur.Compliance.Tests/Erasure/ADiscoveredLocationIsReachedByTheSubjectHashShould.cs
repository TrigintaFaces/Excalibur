// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Compliance.Encryption;
using Excalibur.Compliance.Erasure;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Compliance.Tests.Erasure;

/// <summary>
/// Erasure execution holds only the subject's HASH and asks the inventory for discovered locations with
/// <see cref="DataSubjectIdType.Hash"/>. A location recorded under the raw identifier must be found that way,
/// or its key is never destroyed.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Compliance")]
public sealed class ADiscoveredLocationIsReachedByTheSubjectHashShould
{
	private const string Pepper = "test-pepper-0123456789abcdef0123456789ab";

	/// <summary>LIVENESS on the erasure path: discover by hash, find the location recorded by raw id.</summary>
	[Fact]
	public async Task Find_a_location_recorded_under_the_raw_id_when_discovering_by_hash()
	{
		await using var provider = BuildProvider(out var keys);
		_ = await keys.RotateKeyAsync("location-key", EncryptionAlgorithm.Aes256Gcm, "pii", null, CancellationToken.None);

		var store = provider.GetRequiredService<IDataInventoryStore>();
		await store.RecordDiscoveredLocationAsync(Location("location-key"), "user-42", CancellationToken.None);

		var hash = provider.GetRequiredService<IDataSubjectHasher>().HashDataSubjectId("user-42");
		await using var scope = provider.CreateAsyncScope();
		var inventory = await scope.ServiceProvider.GetRequiredService<IDataInventoryService>()
			.DiscoverAsync(hash, DataSubjectIdType.Hash, tenantId: null, CancellationToken.None);

		inventory.Locations.Count.ShouldBe(1, "erasure holds only the hash; a miss here leaves the key undestroyed");
		inventory.AssociatedKeys.Select(k => k.KeyId).ShouldContain("location-key");
	}

	/// <summary>The natural-id read is unchanged: discovering by the raw id still finds the location.</summary>
	[Fact]
	public async Task Still_find_the_location_when_discovering_by_the_raw_id()
	{
		await using var provider = BuildProvider(out _);
		var store = provider.GetRequiredService<IDataInventoryStore>();
		await store.RecordDiscoveredLocationAsync(Location("other-key"), "user-43", CancellationToken.None);

		await using var scope = provider.CreateAsyncScope();
		var inventory = await scope.ServiceProvider.GetRequiredService<IDataInventoryService>()
			.DiscoverAsync("user-43", DataSubjectIdType.UserId, tenantId: null, CancellationToken.None);

		inventory.Locations.Count.ShouldBe(1);
	}

	private static ServiceProvider BuildProvider(out InMemoryKeyManagementProvider keys)
	{
		keys = new InMemoryKeyManagementProvider(NullLogger<InMemoryKeyManagementProvider>.Instance);
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddSingleton<IKeyManagementProvider>(keys);
		_ = services.Configure<DataSubjectHashingOptions>(o => o.Pepper = Pepper);
		_ = services.AddInMemoryDataInventoryStore();
		_ = services.AddDataInventoryService();
		return services.BuildServiceProvider();
	}

	private static DataLocation Location(string keyId) => new()
	{
		StoreKind = DataStoreKind.EventStore,
		TableName = "Customers",
		FieldName = "Email",
		DataCategory = "PII",
		RecordId = "row-1",
		KeyId = keyId,
	};
}
