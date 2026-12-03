// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.LeaderElection;
using Excalibur.Dispatch.LeaderElection.Fencing;
using Excalibur.Integration.Tests.Data;
using Excalibur.LeaderElection.SqlServer;

using Microsoft.Data.SqlClient;

using Tests.Shared.Infrastructure;

namespace Excalibur.Integration.Tests.LeaderElection;

/// <summary>
/// Token order must equal tenure order on SQL Server: a candidate whose application-lock session ends
/// between its claim and the publication of its tenure must not obtain a fencing token above the
/// candidate that claimed the lock after it.
/// </summary>
/// <remarks>
/// <para>
/// The interleaving: A takes <c>sp_getapplock</c> and stalls right after the claim statement returns; A's
/// session is killed, which frees the lock; B claims and leads with token tB; A resumes. If A draws its
/// token on any channel other than the lock session, the draw lands after B's and raises the sequence's
/// high-water mark above tB, so every write B fences is refused while B is the only holder. Drawing the
/// token in the same batch that takes the lock makes A's token precede B's claim.
/// </para>
/// <para>
/// Both hosts are composed through the public registration, so the arm also proves the built-in reader
/// is what the election mints against.
/// </para>
/// </remarks>
[Collection(SqlServerTestCollection.CollectionName)]
[Trait("Category", "Integration")]
[Trait("Component", "LeaderElection")]
[Trait("Database", "SqlServer")]
public sealed class SqlServerFencingTokenOrderShould
{
	private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
	private readonly SqlServerContainerFixture _fixture;

	public SqlServerFencingTokenOrderShould(SqlServerContainerFixture fixture) => _fixture = fixture;

	[Fact]
	public async Task NotLetASupersededClaimOutrankTheCurrentHolder()
	{
		var ct = TestContext.Current.CancellationToken;
		_fixture.DockerAvailable.ShouldBeTrue("token order is a fencing safety property; this real-SQL-Server arm must never be skipped");

		// sys.dm_tran_locks shows at most 32 characters of an application-lock name; keep it shorter.
		var resource = "tko-" + Guid.NewGuid().ToString("N")[..12];
		var hostA = Compose(resource);
		await using var hostB = Compose(resource);
		var a = hostA.GetRequiredService<SqlServerLeaderElection>();
		var b = hostB.GetRequiredService<SqlServerLeaderElection>();
		var reader = hostB.GetRequiredService<IFencingTokenProvider>();

		var claimed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		a.AfterClaimForTesting = async token =>
		{
			a.AfterClaimForTesting = null; // stall only the first claim
			claimed.TrySetResult();
			await resume.Task.WaitAsync(token).ConfigureAwait(false);
		};

		var startA = a.StartAsync(ct);
		try
		{
			await claimed.Task.WaitAsync(Timeout, ct);
			await KillLockSessionAsync(resource, ct);

			await b.StartAsync(ct);
			(await WaitHelpers.WaitUntilAsync(() => b.IsLeader, Timeout, cancellationToken: ct)).ShouldBeTrue(
				"B never acquired the lock that A's killed session released");
			var tB = b.CurrentLeadership!.Value.FencingToken!.Value;

			resume.TrySetResult();
			await startA.WaitAsync(Timeout, ct);
			var tA = a.CurrentLeadership?.FencingToken;
			TestContext.Current.TestOutputHelper?.WriteLine($"tA={tA} tB={tB} mark={await reader.GetTokenAsync(resource, ct)}");

			(await reader.GetTokenAsync(resource, ct)).ShouldBe(tB,
				"the superseded candidate advanced the fence past the current holder's token");
			(await reader.ValidateTokenAsync(resource, tB, ct)).ShouldBeTrue(
				"the only lock holder's fenced writes are refused");
			if (tA is { } staleToken)
			{
				staleToken.ShouldBeLessThan(tB, "a superseded claim obtained a token above the current holder's");
			}
		}
		finally
		{
			resume.TrySetResult();
			// A's session was killed by the test, so releasing it reports a transport error.
			try { await a.StopAsync(CancellationToken.None); }
			catch (SqlException) { }
			try { await hostA.DisposeAsync(); }
			catch (SqlException) { }
			await b.StopAsync(CancellationToken.None);
		}
	}

	[Fact]
	public async Task StillLeadWithAValidTokenWhenUncontested()
	{
		var ct = TestContext.Current.CancellationToken;
		_fixture.DockerAvailable.ShouldBeTrue("the liveness partner of the token-order arm must never be skipped");

		var resource = "tkl-" + Guid.NewGuid().ToString("N")[..12];
		await using var host = Compose(resource);
		var election = host.GetRequiredService<SqlServerLeaderElection>();
		var reader = host.GetRequiredService<IFencingTokenProvider>();

		await election.StartAsync(ct);
		try
		{
			(await WaitHelpers.WaitUntilAsync(() => election.IsLeader, Timeout, cancellationToken: ct)).ShouldBeTrue(
				"an uncontested candidate never led");
			var token = election.CurrentLeadership!.Value.FencingToken!.Value;
			token.ShouldBeGreaterThan(0L);
			(await reader.GetTokenAsync(resource, ct)).ShouldBe(token);
			(await reader.ValidateTokenAsync(resource, token, ct)).ShouldBeTrue();
		}
		finally
		{
			await election.StopAsync(CancellationToken.None);
		}
	}

	private async Task KillLockSessionAsync(string resource, CancellationToken ct)
	{
		await using var connection = new SqlConnection(_fixture.ConnectionString);
		await connection.OpenAsync(ct);
		await using var kill = connection.CreateCommand();
		kill.CommandText = """
			DECLARE @spid int = (SELECT TOP (1) request_session_id FROM sys.dm_tran_locks
				WHERE resource_type = N'APPLICATION' AND request_mode = N'X' AND resource_description LIKE N'%' + @r + N'%');
			IF @spid IS NULL THROW 50000, N'lock session not found', 1;
			DECLARE @k nvarchar(32) = N'KILL ' + CAST(@spid AS nvarchar(11));
			EXEC (@k);
			""";
		_ = kill.Parameters.AddWithValue("@r", resource);
		_ = await kill.ExecuteNonQueryAsync(ct);
	}

	private ServiceProvider Compose(string resource)
	{
		var connectionString = _fixture.ConnectionString;
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddExcalibur(excalibur =>
			excalibur.AddLeaderElection(election =>
				election.UseSqlServer(sql => sql.ConnectionString(connectionString).LockResource(resource))));
		_ = services.Configure<LeaderElectionOptions>(options =>
		{
			options.EnableHealthChecks = false;
			options.StepDownWhenUnhealthy = false;
			options.RetryInterval = TimeSpan.FromMilliseconds(250);
		});
		return services.BuildServiceProvider();
	}
}
