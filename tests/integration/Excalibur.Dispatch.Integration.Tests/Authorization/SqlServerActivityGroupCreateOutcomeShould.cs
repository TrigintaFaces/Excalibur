// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;
using System.Globalization;

using Excalibur.A3.Authorization;
using Excalibur.Data;

using Microsoft.Data.SqlClient;

namespace Excalibur.Dispatch.Integration.Tests.Authorization;

/// <summary>Checks the public create outcome against the shipped schema and actual command completion.</summary>
[Collection(ContainerCollections.SqlServer)]
[Trait("Category", "Integration")]
[Trait("Component", "A3")]
[Trait("Pattern", "Store")]
[SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities",
	Justification = "Only this fixture's generated schema/lock identifiers and fixed test SQL enter command text; values use parameters.")]
public sealed class SqlServerActivityGroupCreateOutcomeShould(SqlServerFixture fixture) : IAsyncLifetime
{
	private static readonly TimeSpan OperationTimeout = TimeSpan.FromSeconds(20);
	private readonly string _schema = "ago_" + Guid.NewGuid().ToString("N");

	public async ValueTask InitializeAsync()
	{
		using var deadline = CreateDeadline();
		await ShippedActivityGroupSchema.ProvisionSqlServerAsync(fixture.ConnectionString, _schema, deadline.Token);
	}

	public async ValueTask DisposeAsync()
	{
		// Cleanup has its own budget, independent of a failed or canceled test's token.
		using var cleanup = new CancellationTokenSource(OperationTimeout);
		await using var connection = new SqlConnection(fixture.ConnectionString);
		await connection.OpenAsync(cleanup.Token);
		await ExecuteAsync(connection, $"""
			DROP TABLE IF EXISTS [{_schema}].[ActivityGroup];
			DROP TABLE IF EXISTS [{_schema}].[Audit];
			IF SCHEMA_ID(N'{_schema}') IS NOT NULL EXEC(N'DROP SCHEMA [{_schema}]');
			""", cleanup.Token);
	}

	[Theory]
	[InlineData(false, false)]
	[InlineData(true, false)]
	[InlineData(false, true)]
	[InlineData(true, true)]
	public async Task ReportOnlyInsertedMembershipAndPreserveTheCallerSetting(bool noCount, bool auditTrigger)
	{
		using var deadline = CreateDeadline();
		var token = deadline.Token;
		await using var provider = CreateProvider();
		await using var scope = provider.CreateAsyncScope();
		var (store, connection) = await ResolveAsync(scope.ServiceProvider, noCount, token);
		if (auditTrigger)
		{
			await InstallAuditTriggerAsync(connection, null, failAfterGate: false, token);
		}

		// The trailing-space owner is accepted by this explicit store API and has its own length-aware key.
		const string tenant = "owner";
		const string otherTenant = "owner ";
		const string group = "Operators";
		var results = new List<int>();
		results.Add(await store.CreateActivityGroupAsync(tenant, group, "Read", token));
		await AssertSessionAsync(connection, noCount, token);
		await AssertCountsAsync(connection, 1, auditTrigger ? 3 : null, token);
		results.Add(await store.CreateActivityGroupAsync(tenant, group, "Read", token));
		await AssertSessionAsync(connection, noCount, token);
		await AssertCountsAsync(connection, 1, auditTrigger ? 3 : null, token);
		results.Add(await store.CreateActivityGroupAsync(tenant, group, "Write", token));
		await AssertSessionAsync(connection, noCount, token);
		await AssertCountsAsync(connection, 2, auditTrigger ? 6 : null, token);
		results.Add(await store.CreateActivityGroupAsync(otherTenant, group, "Read", token));
		await AssertSessionAsync(connection, noCount, token);
		await AssertCountsAsync(connection, 3, auditTrigger ? 9 : null, token);

		await AssertMembershipAsync(store, tenant, group, ["Read", "Write"], token);
		await AssertMembershipAsync(store, otherTenant, group, ["Read"], token);
		results.ShouldBe([1, 0, 1, 1], "Only the outer membership INSERT determines each public outcome.");
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task SerializeTwoIndependentCreatesAndReportOneWinner(bool noCount)
	{
		using var deadline = CreateDeadline();
		var token = deadline.Token;
		await using var provider = CreateProvider();
		await using var firstScope = provider.CreateAsyncScope();
		await using var secondScope = provider.CreateAsyncScope();
		var (firstStore, firstConnection) = await ResolveAsync(firstScope.ServiceProvider, noCount, token);
		var (secondStore, secondConnection) = await ResolveAsync(secondScope.ServiceProvider, noCount, token);
		var firstSession = await ScalarAsync(firstConnection, "SELECT @@SPID;", token);
		var secondSession = await ScalarAsync(secondConnection, "SELECT @@SPID;", token);
		firstSession.ShouldNotBe(secondSession);
		var resource = _schema + "_race";
		await InstallAuditTriggerAsync(firstConnection, resource, failAfterGate: false, token);
		await using var blocker = new SqlConnection(fixture.ConnectionString);
		await blocker.OpenAsync(token);
		await AcquireGateAsync(blocker, resource, token);
		var blockerSession = await ScalarAsync(blocker, "SELECT @@SPID;", token);
		Task<int>? first = null;
		Task<int>? second = null;
		try
		{
			first = firstStore.CreateActivityGroupAsync("race-owner", "Operators", "Read", token);
			await WaitForBlockedAsync(firstSession, blockerSession, token);
			second = secondStore.CreateActivityGroupAsync("race-owner", "Operators", "Read", token);
			await WaitForBlockedAsync(secondSession, firstSession, token);
			first.IsCompleted.ShouldBeFalse();
			second.IsCompleted.ShouldBeFalse();
			await ReleaseGateAsync(blocker, resource);
			var outcomes = await Task.WhenAll(first, second).WaitAsync(OperationTimeout, token);
			await AssertCountsAsync(firstConnection, 1, 3, token);
			await AssertMembershipAsync(firstStore, "race-owner", "Operators", ["Read"], token);
			await AssertSessionAsync(firstConnection, noCount, token);
			await AssertSessionAsync(secondConnection, noCount, token);
			outcomes.Order().ShouldBe([0, 1]);
		}
		finally
		{
			await ReleaseAndDrainAsync(blocker, resource, deadline, first, second);
		}
	}

	[Fact]
	public async Task ObserveALateTriggerFailureInsteadOfReturningAnEarlierResultSet()
	{
		using var deadline = CreateDeadline();
		var token = deadline.Token;
		await using var provider = CreateProvider();
		await using var scope = provider.CreateAsyncScope();
		var (store, connection) = await ResolveAsync(scope.ServiceProvider, noCount: true, token);
		var session = await ScalarAsync(connection, "SELECT @@SPID;", token);
		var resource = _schema + "_late";
		await InstallAuditTriggerAsync(connection, resource, failAfterGate: true, token);
		await using var blocker = new SqlConnection(fixture.ConnectionString);
		await blocker.OpenAsync(token);
		await AcquireGateAsync(blocker, resource, token);
		var blockerSession = await ScalarAsync(blocker, "SELECT @@SPID;", token);
		Task<int>? pending = null;
		try
		{
			pending = store.CreateActivityGroupAsync("late-owner", "Operators", "Read", token);
			// The trigger's decoy SELECTs precede this lock. The server is demonstrably still executing.
			await WaitForBlockedAsync(session, blockerSession, token);
			pending.IsCompleted.ShouldBeFalse("A result set from a trigger cannot complete Create early.");
			await ReleaseGateAsync(blocker, resource);
			var failure = await CaptureFailureAsync(pending);
			var sqlFailure = failure.ShouldBeOfType<SqlException>();
			sqlFailure.Errors.Cast<SqlError>().ShouldContain(error => error.Number == 51071);
			await AssertSessionAsync(connection, noCount: true, token);
			await AssertCountsAsync(connection, 0, 0, token);
		}
		finally
		{
			await ReleaseAndDrainAsync(blocker, resource, deadline, pending);
		}
	}

	[Fact]
	public async Task ObserveCancellationWhileTheCommandStillOwnsTheInsert()
	{
		using var deadline = CreateDeadline();
		using var cancelCommand = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
		var token = deadline.Token;
		await using var provider = CreateProvider();
		await using var scope = provider.CreateAsyncScope();
		var (store, connection) = await ResolveAsync(scope.ServiceProvider, noCount: false, token);
		var session = await ScalarAsync(connection, "SELECT @@SPID;", token);
		var resource = _schema + "_cancel";
		await InstallAuditTriggerAsync(connection, resource, failAfterGate: false, token);
		await using var blocker = new SqlConnection(fixture.ConnectionString);
		await blocker.OpenAsync(token);
		await AcquireGateAsync(blocker, resource, token);
		var blockerSession = await ScalarAsync(blocker, "SELECT @@SPID;", token);
		Task<int>? pending = null;
		try
		{
			pending = store.CreateActivityGroupAsync("canceled-owner", "Operators", "Read", cancelCommand.Token);
			await WaitForBlockedAsync(session, blockerSession, token);
			pending.IsCompleted.ShouldBeFalse();
			await cancelCommand.CancelAsync();
			var failure = await CaptureFailureAsync(pending);
			IsCancellation(failure, cancelCommand.Token).ShouldBeTrue(
				$"Expected command cancellation before releasing the gate, got {failure.GetType().Name}: {failure.Message}");
			// This schedule cancels an uncommitted trigger. It is not a general cancellation/rollback promise.
			await ReleaseGateAsync(blocker, resource);
			await ExecuteAsync(connection, "IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;", token);
			await AssertSessionAsync(connection, noCount: false, token);
			await AssertCountsAsync(connection, 0, 0, token);
		}
		finally
		{
			await ReleaseAndDrainAsync(blocker, resource, cancelCommand, pending);
		}
	}

	[Fact]
	public async Task RefuseAPrecanceledCreateWithoutAddingMembership()
	{
		using var deadline = CreateDeadline();
		using var canceled = new CancellationTokenSource();
		await using var provider = CreateProvider();
		await using var scope = provider.CreateAsyncScope();
		var (store, connection) = await ResolveAsync(scope.ServiceProvider, noCount: true, deadline.Token);
		await canceled.CancelAsync();
		var pending = store.CreateActivityGroupAsync("canceled-owner", "Operators", "Read", canceled.Token);
		try
		{
			var failure = await CaptureFailureAsync(pending);
			failure.ShouldBeAssignableTo<OperationCanceledException>();
			pending.IsCanceled.ShouldBeTrue();
			await AssertSessionAsync(connection, noCount: true, deadline.Token);
			await AssertCountsAsync(connection, 0, null, deadline.Token);
		}
		finally
		{
			await DrainAsync(canceled, pending);
		}
	}

	private ServiceProvider CreateProvider()
	{
		var services = new ServiceCollection();
		services.AddLogging();
		services.AddScoped<IDomainDb>(_ => new DomainDb(new SqlConnection(fixture.ConnectionString)));
		services.AddExcaliburA3Core().UseSqlServer(options => options.SchemaName = _schema);
		return services.BuildServiceProvider();
	}

	private static CancellationTokenSource CreateDeadline()
	{
		var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
		deadline.CancelAfter(TimeSpan.FromSeconds(50));
		return deadline;
	}

	private static async Task<(IActivityGroupStore Store, SqlConnection Connection)> ResolveAsync(
		IServiceProvider services, bool noCount, CancellationToken cancellationToken)
	{
		// DomainDb.Connection opens and owns this connection; the same scoped instance backs the public store.
		var connection = (SqlConnection)services.GetRequiredService<IDomainDb>().Connection;
		await ExecuteAsync(connection, noCount ? "SET NOCOUNT ON;" : "SET NOCOUNT OFF;", cancellationToken);
		await AssertSessionAsync(connection, noCount, cancellationToken);
		return (services.GetRequiredService<IActivityGroupStore>(), connection);
	}

	private async Task InstallAuditTriggerAsync(
		SqlConnection connection, string? resource, bool failAfterGate, CancellationToken cancellationToken)
	{
		(await ScalarAsync(connection,
			"SELECT CONVERT(int,value_in_use) FROM sys.configurations WHERE name=N'disallow results from triggers';",
			cancellationToken)).ShouldBe(0, "This compatibility fixture requires result sets from triggers; it never changes instance policy.");
		await ExecuteAsync(connection, $"""
			CREATE TABLE [{_schema}].[Audit]
			(TenantId nvarchar(64) NOT NULL, GroupName nvarchar(128) NOT NULL, ActivityName nvarchar(256) NOT NULL, CopyNumber int NOT NULL);
			""", cancellationToken);
		var gate = resource is null ? string.Empty : $"""
			DECLARE @lockResult int;
			EXEC @lockResult=sys.sp_getapplock @Resource=N'{resource}', @LockMode=N'Exclusive',
			    @LockOwner=N'Transaction', @LockTimeout=45000;
			IF @lockResult < 0 THROW 51072, 'The test trigger could not acquire its gate.', 1;
			""";
		var fail = failAfterGate ? "THROW 51071, 'Late activity-group trigger failure.', 1;" : string.Empty;
		await ExecuteAsync(connection, $"""
			CREATE TRIGGER [{_schema}].[AuditInsert] ON [{_schema}].[ActivityGroup] AFTER INSERT AS
			BEGIN
			    SET NOCOUNT OFF;
			    IF NOT EXISTS (SELECT 1 FROM inserted) RETURN;
			    INSERT [{_schema}].[Audit] (TenantId, GroupName, ActivityName, CopyNumber)
			    SELECT i.TenantId, i.Name, i.ActivityName, n.Value FROM inserted i CROSS JOIN (VALUES(1),(2),(3)) n(Value);
			    SELECT 927 AS NotTheInsertionOutcome;
			    SELECT n.Value AS AnotherDecoy FROM (VALUES(41),(42)) n(Value);
			    {gate}
			    {fail}
			END;
			""", cancellationToken);
	}

	private async Task AssertCountsAsync(SqlConnection connection, int memberships, int? auditRows, CancellationToken cancellationToken)
	{
		(await ScalarAsync(connection, $"SELECT COUNT(*) FROM [{_schema}].[ActivityGroup];", cancellationToken)).ShouldBe(memberships);
		if (auditRows is not null)
		{
			(await ScalarAsync(connection, $"SELECT COUNT(*) FROM [{_schema}].[Audit];", cancellationToken)).ShouldBe(auditRows.Value);
		}
	}

	private static async Task AssertMembershipAsync(IActivityGroupStore store, string tenant, string group,
		string[] expected, CancellationToken cancellationToken)
	{
		var actual = await store.FindActivityGroupsAsync(tenant, cancellationToken);
		actual.Count.ShouldBe(1);
		actual.ShouldContainKey(SegmentedKey.Compose(tenant, group));
		actual[SegmentedKey.Compose(tenant, group)].Order(StringComparer.Ordinal).ShouldBe(expected.Order(StringComparer.Ordinal));
	}

	private static async Task AssertSessionAsync(SqlConnection connection, bool noCount, CancellationToken cancellationToken) =>
		(await ScalarAsync(connection, "SELECT @@OPTIONS & 512;", cancellationToken)).ShouldBe(noCount ? 512 : 0);

	private async Task WaitForBlockedAsync(int session, int blocker, CancellationToken cancellationToken)
	{
		using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		deadline.CancelAfter(OperationTimeout);
		await using var observer = new SqlConnection(fixture.ConnectionString);
		await observer.OpenAsync(deadline.Token);
		while (await ScalarAsync(observer, """
			SELECT COUNT(*) FROM sys.dm_exec_requests
			WHERE session_id=@session AND blocking_session_id=@blocker AND wait_type LIKE N'LCK_M_%';
			""", deadline.Token, ("@session", session), ("@blocker", blocker)) != 1)
		{
			await Task.Delay(TimeSpan.FromMilliseconds(20), deadline.Token); // delay-ok: Poll SQL-owned lock state; the deadline refuses absent blocking.
		}
	}

	private static async Task AcquireGateAsync(SqlConnection connection, string resource, CancellationToken cancellationToken)
	{
		var result = await ScalarAsync(connection, """
			DECLARE @result int;
			EXEC @result=sys.sp_getapplock @Resource=@resource, @LockMode=N'Exclusive', @LockOwner=N'Session', @LockTimeout=0;
			SELECT @result;
			""", cancellationToken, ("@resource", resource));
		result.ShouldBeGreaterThanOrEqualTo(0);
	}

	private static async Task ReleaseGateAsync(SqlConnection connection, string resource)
	{
		using var cleanup = new CancellationTokenSource(OperationTimeout);
		await ExecuteAsync(connection, """
			IF APPLOCK_MODE(N'public', @resource, N'Session') <> N'NoLock'
			    EXEC sys.sp_releaseapplock @Resource=@resource, @LockOwner=N'Session';
			""", cleanup.Token, ("@resource", resource));
	}

	private static async Task<Exception> CaptureFailureAsync(Task<int> pending)
	{
		try
		{
			_ = await pending.WaitAsync(OperationTimeout, CancellationToken.None);
		}
		catch (Exception exception) when (pending.IsCompleted && exception is not TimeoutException)
		{
			return exception;
		}
		throw new InvalidOperationException("Create completed successfully instead of observing the command failure.");
	}

	private static bool IsCancellation(Exception exception, CancellationToken requested)
	{
		if (!requested.IsCancellationRequested)
		{
			return false;
		}
		if (exception is OperationCanceledException)
		{
			return true;
		}
		if (exception is not SqlException sql)
		{
			return false;
		}
		// Reuse the observed 7.1.1 attention shape from the actual SQL backfill fixture, not arbitrary SqlExceptions.
		var marker = false;
		foreach (SqlError error in sql.Errors)
		{
			if (error.Number != 0 || error.State != 0 || error.Class != 11)
			{
				return false;
			}
			marker |= string.Equals(error.Message, "Operation cancelled by user.", StringComparison.Ordinal);
		}
		return marker;
	}

	private static async Task ReleaseAndDrainAsync(SqlConnection blocker, string resource,
		CancellationTokenSource cancellation, params Task<int>?[] tasks)
	{
		try
		{
			await ReleaseGateAsync(blocker, resource);
		}
		finally
		{
			await DrainAsync(cancellation, tasks);
		}
	}

	private static async Task DrainAsync(CancellationTokenSource cancellation, params Task<int>?[] tasks)
	{
		await cancellation.CancelAsync();
		var all = Task.WhenAll(tasks.OfType<Task<int>>());
		try
		{
			_ = await all.WaitAsync(OperationTimeout, CancellationToken.None);
		}
		catch (Exception) when (all.IsCompleted)
		{
			// Observe completed failures; an incomplete drain exceeds the budget and fails the test.
		}
	}

	private static async Task ExecuteAsync(SqlConnection connection, string sql, CancellationToken cancellationToken,
		params (string Name, object Value)[] parameters)
	{
		await using var command = connection.CreateCommand();
		command.CommandText = sql;
		command.CommandTimeout = 20;
		foreach (var parameter in parameters)
		{
			command.Parameters.AddWithValue(parameter.Name, parameter.Value);
		}
		_ = await command.ExecuteNonQueryAsync(cancellationToken);
	}

	private static async Task<int> ScalarAsync(SqlConnection connection, string sql, CancellationToken cancellationToken,
		params (string Name, object Value)[] parameters)
	{
		await using var command = connection.CreateCommand();
		command.CommandText = sql;
		command.CommandTimeout = 20;
		foreach (var parameter in parameters)
		{
			command.Parameters.AddWithValue(parameter.Name, parameter.Value);
		}
		return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken)
			?? throw new InvalidOperationException("The fixture expected an integer SQL result."), CultureInfo.InvariantCulture);
	}
}
