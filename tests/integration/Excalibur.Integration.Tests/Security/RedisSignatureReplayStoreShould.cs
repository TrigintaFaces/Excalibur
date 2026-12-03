// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Integration.Tests.Data.EventStore;
using Excalibur.Security;

using StackExchange.Redis;

namespace Excalibur.Integration.Tests.Security;

/// <summary>
/// The Redis replay store against a real Redis server: atomic claims, leases and retention on the server's
/// clock, success recorded without the claim, and release limited to the caller's own claim.
/// </summary>
[Collection(RedisEventStoreTestCollection.CollectionName)]
[Trait("Category", "Integration")]
[Trait("Component", "Security")]
public sealed class RedisSignatureReplayStoreShould(RedisEventStoreContainerFixture fixture)
{
	[Fact]
	public async Task GrantExactlyOneOfManyConcurrentClaims()
	{
		var (store, connection) = await CreateAsync();
		await using var _ = connection;
		var key = NewKey();

		var claims = await Task.WhenAll(Enumerable.Range(0, 32)
			.Select(_ => store.TryClaimAsync(key, TimeSpan.FromMinutes(1), CancellationToken.None).AsTask()));

		claims.Count(static c => c.Outcome == SignatureReplayOutcome.Claimed).ShouldBe(1);
		claims.Count(static c => c.Outcome == SignatureReplayOutcome.InFlight).ShouldBe(31);
	}

	[Fact]
	public async Task AnswerInFlightWhileClaimed_AndAdmitATakeoverOnceTheLeaseLapses()
	{
		var (store, connection) = await CreateAsync();
		await using var _ = connection;
		var key = NewKey();

		(await store.TryClaimAsync(key, TimeSpan.FromMilliseconds(400), CancellationToken.None)).Outcome.ShouldBe(SignatureReplayOutcome.Claimed);
		(await store.TryClaimAsync(key, TimeSpan.FromMinutes(1), CancellationToken.None)).Outcome.ShouldBe(SignatureReplayOutcome.InFlight);

		await Task.Delay(TimeSpan.FromMilliseconds(900));

		(await store.TryClaimAsync(key, TimeSpan.FromMinutes(1), CancellationToken.None)).Outcome
			.ShouldBe(SignatureReplayOutcome.Claimed, "a crashed holder's claim must lapse on the server's clock");
	}

	[Fact]
	public async Task RecordASuccessAfterTheClaimWasTakenOver_AndKeepItAgainstTheNewHoldersRelease()
	{
		var (store, connection) = await CreateAsync();
		await using var _ = connection;
		var key = NewKey();

		var slow = await store.TryClaimAsync(key, TimeSpan.FromMilliseconds(400), CancellationToken.None);
		await Task.Delay(TimeSpan.FromMilliseconds(900));
		var takeover = await store.TryClaimAsync(key, TimeSpan.FromMinutes(1), CancellationToken.None);
		takeover.Outcome.ShouldBe(SignatureReplayOutcome.Claimed);

		(await store.CompleteAsync(key, slow.Token!, TimeSpan.FromMinutes(5), CancellationToken.None))
			.ShouldBeTrue("completing over another caller's live claim is a double execution and must be reported");
		(await store.ReleaseAsync(key, takeover.Token!, CancellationToken.None)).ShouldBeFalse();

		(await store.TryClaimAsync(key, TimeSpan.FromMinutes(1), CancellationToken.None)).Outcome
			.ShouldBe(SignatureReplayOutcome.Consumed, "a success is never undone by another caller's release");
	}

	[Fact]
	public async Task LeaveALiveClaimInPlace_WhenReleasedWithAStaleToken()
	{
		var (store, connection) = await CreateAsync();
		await using var _ = connection;
		var key = NewKey();

		var holder = await store.TryClaimAsync(key, TimeSpan.FromMinutes(1), CancellationToken.None);

		(await store.ReleaseAsync(key, "not-the-holder", CancellationToken.None)).ShouldBeFalse();
		(await store.TryClaimAsync(key, TimeSpan.FromMinutes(1), CancellationToken.None)).Outcome.ShouldBe(SignatureReplayOutcome.InFlight);

		(await store.ReleaseAsync(key, holder.Token!, CancellationToken.None)).ShouldBeTrue();
		(await store.TryClaimAsync(key, TimeSpan.FromMinutes(1), CancellationToken.None)).Outcome
			.ShouldBe(SignatureReplayOutcome.Claimed, "the holder's own release admits a redelivery");
	}

	[Fact]
	public async Task KeepTheConsumedMarkForItsRetention_ThenLetItGo()
	{
		var (store, connection) = await CreateAsync();
		await using var _ = connection;
		var key = NewKey();

		var claim = await store.TryClaimAsync(key, TimeSpan.FromMinutes(1), CancellationToken.None);
		(await store.CompleteAsync(key, claim.Token!, TimeSpan.FromMilliseconds(600), CancellationToken.None)).ShouldBeFalse();

		(await store.TryClaimAsync(key, TimeSpan.FromMinutes(1), CancellationToken.None)).Outcome.ShouldBe(SignatureReplayOutcome.Consumed);
		await Task.Delay(TimeSpan.FromMilliseconds(1200));
		(await store.TryClaimAsync(key, TimeSpan.FromMinutes(1), CancellationToken.None)).Outcome.ShouldBe(SignatureReplayOutcome.Claimed);
	}

	[Fact]
	public async Task ReplaceThePerProcessStore_WhenRegisteredAfterAddMessageSigning()
	{
		fixture.DockerAvailable.ShouldBeTrue("replay-store evidence requires real Redis; never skip.");
		await using var connection = await ConnectionMultiplexer.ConnectAsync(fixture.ConnectionString);
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddSingleton<IConnectionMultiplexer>(connection);
		_ = services.AddMessageSigning();
		_ = services.AddRedisSignatureReplayStore(static o => o.KeyPrefix = "wiring:");
		using var provider = services.BuildServiceProvider();

		var store = provider.GetRequiredService<ISignatureReplayStore>();
		store.GetType().Name.ShouldBe("RedisSignatureReplayStore");
		var key = NewKey();
		(await store.TryClaimAsync(key, TimeSpan.FromMinutes(1), CancellationToken.None)).Outcome.ShouldBe(SignatureReplayOutcome.Claimed);
		(await connection.GetDatabase().KeyExistsAsync("wiring:" + key)).ShouldBeTrue("the store writes under its configured prefix");
	}

	private async Task<(ISignatureReplayStore Store, ConnectionMultiplexer Connection)> CreateAsync()
	{
		fixture.DockerAvailable.ShouldBeTrue("replay-store evidence requires real Redis; never skip.");
		var connection = await ConnectionMultiplexer.ConnectAsync(fixture.ConnectionString);
		var services = new ServiceCollection();
		_ = services.AddSingleton<IConnectionMultiplexer>(connection);
		_ = services.AddRedisSignatureReplayStore();
		return (services.BuildServiceProvider().GetRequiredService<ISignatureReplayStore>(), connection);
	}

	private static string NewKey() => Guid.NewGuid().ToString("N");
}
