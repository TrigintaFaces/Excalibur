// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.AuditLogging.Tests;

/// <summary>
/// The actor index is deterministic per (tenant, actor), distinct across actors and across tenants, keyed (a
/// different signing key yields a different index), and refuses to compute without a key.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Compliance")]
public sealed class AuditActorIndexShould
{
	private static readonly byte[] KeyA = Enumerable.Range(1, 32).Select(static i => (byte)i).ToArray();
	private static readonly byte[] KeyB = Enumerable.Range(2, 32).Select(static i => (byte)i).ToArray();

	[Fact]
	public async Task Give_one_actor_in_one_tenant_one_index_value()
	{
		var index = new AuditActorIndex(Keys(KeyA));

		var first = (await index.ComputeAsync("tenant-1", "alice", CancellationToken.None)).Hash;
		var second = (await index.ComputeAsync("tenant-1", "alice", CancellationToken.None)).Hash;

		first.Length.ShouldBe(32);
		second.ShouldBe(first, "liveness: a lookup recomputes the value the write stored");
	}

	[Fact]
	public async Task Separate_actors_tenants_and_keys()
	{
		var index = new AuditActorIndex(Keys(KeyA));
		var alice = (await index.ComputeAsync("tenant-1", "alice", CancellationToken.None)).Hash;

		(await index.ComputeAsync("tenant-1", "bob", CancellationToken.None)).Hash
			.ShouldNotBe(alice, "another actor has another index value");
		(await index.ComputeAsync("tenant-2", "alice", CancellationToken.None)).Hash
			.ShouldNotBe(alice, "the same actor indexes differently in another tenant, so tenants cannot be correlated");
		(await new AuditActorIndex(Keys(KeyB)).ComputeAsync("tenant-1", "alice", CancellationToken.None)).Hash
			.ShouldNotBe(alice, "the index is keyed: without the key it cannot be recomputed from a guessed actor id");
	}

	[Fact]
	public async Task Refuse_to_compute_without_a_key()
	{
		var index = new AuditActorIndex(Keys([]));

		_ = await Should.ThrowAsync<InvalidOperationException>(
			() => index.ComputeAsync("tenant-1", "alice", CancellationToken.None).AsTask());
	}

	private static IAuditSigningKeyProvider Keys(byte[] key)
	{
		var provider = A.Fake<IAuditSigningKeyProvider>();
		A.CallTo(() => provider.GetCurrentSigningKeyAsync(A<CancellationToken>._))
			.ReturnsLazily(() => new ValueTask<(string KeyId, byte[] Key)>(("k", key)));
		return provider;
	}
}
