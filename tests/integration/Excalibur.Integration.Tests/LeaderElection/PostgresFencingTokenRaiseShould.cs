// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

using Excalibur.Dispatch.LeaderElection.Fencing;

using Npgsql;

using Tests.Shared.Fixtures;

namespace Excalibur.Integration.Tests.LeaderElection;

/// <summary>
/// Real-PostgreSQL locks on raising the fencing sequence to an observed high-water. The raise must never lower
/// the counter, so no token is issued twice, even while other sessions mint concurrently; and it must land on the
/// floor from both the never-drawn state and the drawn state.
/// </summary>
[Collection(PostgresLeaderElectionTestCollection.CollectionName)]
[Trait("Category", "Integration")]
[Trait("Component", "LeaderElection")]
[Trait("Database", "Postgres")]
public sealed class PostgresFencingTokenRaiseShould(PostgresContainerFixture fixture)
{
	// A raise that reads the counter and then sets it, while a concurrent mint advances it in between, writes the
	// older value back and the next mint re-issues a token. Measured on the shipped single-statement raise: about
	// one draw in twelve repeated under this load.
	[Fact]
	public async Task Never_issue_a_token_twice_while_raises_race_concurrent_mints()
	{
		fixture.DockerAvailable.ShouldBeTrue("the raise/mint race exists only on a real PostgreSQL sequence and is never skipped");
		await using var services = CreateServices();
		var issuer = services.GetRequiredService<IFencingTokenIssuer>();
		var resource = "raise-race-" + Guid.NewGuid().ToString("N");
		_ = await issuer.IssueTokenAsync(resource, CancellationToken.None);

		var drawn = new ConcurrentBag<long>();
		var raises = 0;
		using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
		var minters = Enumerable.Range(0, 3).Select(_ => Task.Run(async () =>
		{
			while (!stop.IsCancellationRequested)
			{
				drawn.Add(await issuer.IssueTokenAsync(resource, CancellationToken.None));
			}
		}));
		var raisers = Enumerable.Range(0, 3).Select(_ => Task.Run(async () =>
		{
			while (!stop.IsCancellationRequested)
			{
				// A floor at the start of the stream: a correct raise is a no-op here, so any change it makes is a lowering.
				(await issuer.AdvanceTokenAsync(resource, 1, CancellationToken.None)).ShouldBeTrue();
				_ = Interlocked.Increment(ref raises);
			}
		}));
		await Task.WhenAll(minters.Concat(raisers));

		raises.ShouldBeGreaterThan(0, "the raisers must actually have run");
		drawn.Count.ShouldBeGreaterThan(100, "the minters must actually have drawn");
		var reissued = drawn.GroupBy(static t => t).Where(static g => g.Count() > 1).Select(static g => g.Key).Take(5).ToArray();
		reissued.ShouldBeEmpty($"no token may be issued twice; {drawn.Count} draws, {raises} raises");
	}

	// The never-drawn state: a created sequence reads is_called = false, so its next mint is last_value itself.
	// A raise below it must leave the first mint at 1; a raise above it must make the next mint floor + 1.
	[Theory]
	[InlineData(0, 1)]
	[InlineData(5, 6)]
	public async Task Land_on_the_floor_from_a_created_never_drawn_sequence(long floor, long expectedNext)
	{
		fixture.DockerAvailable.ShouldBeTrue("the unadvanced sequence state exists only on a real PostgreSQL sequence");
		await using var services = CreateServices();
		var issuer = services.GetRequiredService<IFencingTokenIssuer>();
		var resource = "raise-unadvanced-" + Guid.NewGuid().ToString("N");
		await ExecuteAsync($"CREATE SEQUENCE {SequenceName(resource)};");

		(await issuer.AdvanceTokenAsync(resource, floor, CancellationToken.None)).ShouldBeTrue();

		(await issuer.IssueTokenAsync(resource, CancellationToken.None)).ShouldBe(expectedNext);
	}

	// The drawn state: a floor below the counter changes nothing, a floor above it is the next mint's predecessor.
	[Theory]
	[InlineData(3, 8)]
	[InlineData(10, 11)]
	public async Task Land_on_the_floor_from_a_drawn_sequence_and_never_lower_it(long floor, long expectedNext)
	{
		fixture.DockerAvailable.ShouldBeTrue("the advanced sequence state exists only on a real PostgreSQL sequence");
		await using var services = CreateServices();
		var issuer = services.GetRequiredService<IFencingTokenIssuer>();
		var resource = "raise-advanced-" + Guid.NewGuid().ToString("N");
		for (var i = 0; i < 7; i++)
		{
			_ = await issuer.IssueTokenAsync(resource, CancellationToken.None);
		}

		(await issuer.AdvanceTokenAsync(resource, floor, CancellationToken.None)).ShouldBeTrue();

		(await issuer.IssueTokenAsync(resource, CancellationToken.None)).ShouldBe(expectedNext);
	}

	[Fact]
	public async Task Report_no_raise_when_the_resource_has_never_minted()
	{
		fixture.DockerAvailable.ShouldBeTrue("the absent-sequence answer is the server's");
		await using var services = CreateServices();
		var issuer = services.GetRequiredService<IFencingTokenIssuer>();

		(await issuer.AdvanceTokenAsync("raise-absent-" + Guid.NewGuid().ToString("N"), 5, CancellationToken.None)).ShouldBeFalse();
	}

	private ServiceProvider CreateServices()
	{
		var services = new ServiceCollection();
		_ = services.AddPostgresFencingTokenProvider(fixture.ConnectionString);
		return services.BuildServiceProvider();
	}

	private static string SequenceName(string resource) =>
		"fencing_" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(resource)))[..55];

	[System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities",
		Justification = "The only interpolated identifier is the provider's lowercase hex sequence name derived from a test GUID.")]
	private async Task ExecuteAsync(string sql)
	{
		await using var connection = new NpgsqlConnection(fixture.ConnectionString);
		await connection.OpenAsync(CancellationToken.None);
		await using var command = new NpgsqlCommand(sql, connection);
		_ = await command.ExecuteNonQueryAsync(CancellationToken.None);
	}
}
