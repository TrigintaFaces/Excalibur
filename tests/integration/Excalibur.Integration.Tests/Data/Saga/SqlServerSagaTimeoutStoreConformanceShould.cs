// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Saga.Abstractions;
using Excalibur.Saga.SqlServer;
using Excalibur.Testing.Conformance;

using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;

using Shouldly;

using Tests.Shared.Conformance.Saga;

using Xunit;

namespace Excalibur.Integration.Tests.Data.Saga;

/// <summary>
/// Binds <see cref="SqlServerSagaTimeoutStore"/> to the shared <see cref="ISagaTimeoutStore"/> conformance
/// kit against a live SQL Server container.
/// </summary>
/// <remarks>
/// The claim path is a single <c>UPDATE … OUTPUT INSERTED.*</c> over an ordered CTE under
/// <c>READPAST, UPDLOCK, ROWLOCK</c>. Its batch bound and its skip-locked lease are enforced by the
/// database, not by the driver, so only a real server can decide whether the contract holds. Never skipped:
/// when Docker is unavailable the fixture fails rather than passing silently.
/// </remarks>
[Trait("Category", "Integration")]
[Trait("Component", "Core")]
[Trait("Database", "SqlServer")]
[Trait("Pattern", "STORE")]
public sealed class SqlServerSagaTimeoutStoreConformanceShould
	: SagaTimeoutStoreConformanceTestKit, IAsyncLifetime, IClassFixture<SqlServerSagaTimeoutStoreContainerFixture>
{
	private readonly SqlServerSagaTimeoutStoreContainerFixture _fixture;

	/// <summary>
	/// Initializes a new instance of the <see cref="SqlServerSagaTimeoutStoreConformanceShould"/> class.
	/// </summary>
	/// <param name="fixture">The shared SQL Server container fixture.</param>
	public SqlServerSagaTimeoutStoreConformanceShould(SqlServerSagaTimeoutStoreContainerFixture fixture)
	{
		_fixture = fixture;
	}

	/// <inheritdoc/>
	protected override async Task<ISagaTimeoutStore> CreateStoreAsync()
	{
		_fixture.DockerAvailable.ShouldBeTrue(
			"SQL Server container must be available - real-infra conformance is never skipped.");

		await _fixture.EnsureInitializedAsync().ConfigureAwait(false);

		// The single-tenant host shape. This suite used to pass no context at all, so the store resolved its
		// partition by folding an unset ambient value through the storage fold and stamped the reserved
		// untenanted sentinel -- a partition no other component in the framework addresses. A single-tenant
		// deployment operates as the one canonical tenant identity, and that is what these arms round-trip.
		return new SqlServerSagaTimeoutStore(
			_fixture.ConnectionString,
			NullLogger<SqlServerSagaTimeoutStore>.Instance,
			SingleTenantTestContext.Instance);
	}

	[Theory]
	[InlineData(32)]
	[InlineData(450)]
	public async Task PreserveLegalStringIdentifiersAndPayloadThroughClaimAndRetirement(int identifierLength)
	{
		var sagaId = new string('s', identifierLength);
		var timeoutId = new string('t', identifierLength);
		var asOf = DateTimeOffset.UtcNow;
		byte[] payload = [1, 2, 3];
		var timeout = new SagaTimeout(timeoutId, sagaId, "StringIdentitySaga", "StringIdentityTimeout",
			payload, asOf.AddMinutes(-1), asOf.AddMinutes(-2));

		await Store.ScheduleTimeoutAsync(timeout, CancellationToken.None).ConfigureAwait(false);

		var stored = (await Store.GetDueTimeoutsAsync(asOf, CancellationToken.None).ConfigureAwait(false)).ShouldHaveSingleItem();
		stored.TimeoutId.ShouldBe(timeoutId);
		stored.SagaId.ShouldBe(sagaId);
		stored.TimeoutData.ShouldBe(payload);
		var claim = (await Store.ClaimDueTimeoutsAsync(asOf, 1, CancellationToken.None).ConfigureAwait(false)).ShouldHaveSingleItem();
		claim.Timeout.TimeoutId.ShouldBe(timeoutId);
		claim.Timeout.SagaId.ShouldBe(sagaId);
		claim.Timeout.TimeoutData.ShouldBe(payload);
		(await Store.MarkDeliveredAsync(claim, CancellationToken.None).ConfigureAwait(false)).ShouldBe(SagaTimeoutRetirementOutcome.Retired);
		(await Store.GetDueTimeoutsAsync(asOf, CancellationToken.None).ConfigureAwait(false)).ShouldBeEmpty();
	}

	/// <summary>
	/// The claim runs on a pooled connection whose previous user ran a SERIALIZABLE transaction. SQL Server keeps
	/// that isolation level on the connection through the pool and refuses a READPAST hint under it, so a host
	/// that uses a serializable transaction on the same connection string would otherwise stop delivering saga
	/// timeouts. RED input: the claim relying on the connection's inherited level.
	/// </summary>
	[Fact]
	public async Task ClaimOnAPooledConnectionWhoseLastTransactionWasSerializable()
	{
		var asOf = DateTimeOffset.UtcNow;
		var timeout = new SagaTimeout(Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"), "IsolationSaga", "IsolationTimeout",
			[1], asOf.AddMinutes(-1), asOf.AddMinutes(-2));
		await Store.ScheduleTimeoutAsync(timeout, CancellationToken.None).ConfigureAwait(false);

		// Several at once, so whichever pooled connection the claim is handed has been through one.
		var poisoned = new List<SqlConnection>();
		for (var i = 0; i < 8; i++)
		{
			var connection = new SqlConnection(_fixture.ConnectionString);
			await connection.OpenAsync(CancellationToken.None).ConfigureAwait(false);
			await using var transaction = connection.BeginTransaction(System.Data.IsolationLevel.Serializable);
			await using var command = new SqlCommand("SELECT 1", connection, transaction);
			_ = await command.ExecuteScalarAsync(CancellationToken.None).ConfigureAwait(false);
			await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
			poisoned.Add(connection);
		}

		foreach (var connection in poisoned)
		{
			await connection.DisposeAsync().ConfigureAwait(false);
		}

		var claims = await Store.ClaimDueTimeoutsAsync(asOf, 10, CancellationToken.None).ConfigureAwait(false);
		claims.ShouldContain(c => c.Timeout.TimeoutId == timeout.TimeoutId, "the claim must not depend on the isolation level the pooled connection last ran at");
	}

	/// <summary>
	/// A renewed claim's lease restarts on the server clock: once the original lease has run out, a second
	/// processor still cannot claim the timeout, and it can once the renewed lease has run out too.
	/// </summary>
	[Fact]
	public async Task RestartTheLeaseOnTheServerClock_WhenTheCurrentClaimIsRenewed()
	{
		var store = new SqlServerSagaTimeoutStore(
			_fixture.ConnectionString,
			Microsoft.Extensions.Options.Options.Create(new SqlServerSagaTimeoutStoreOptions { LeaseTimeoutSeconds = 2 }),
			NullLogger<SqlServerSagaTimeoutStore>.Instance,
			SingleTenantTestContext.Instance);
		var asOf = DateTimeOffset.UtcNow;
		await store.ScheduleTimeoutAsync(
			new SagaTimeout(Guid.NewGuid().ToString(), Guid.NewGuid().ToString(), "LeaseSaga", "LeaseTimeout",
				null, asOf.AddMinutes(-1), asOf.AddMinutes(-2)),
			CancellationToken.None).ConfigureAwait(false);
		var claim = (await store.ClaimDueTimeoutsAsync(asOf, 1, CancellationToken.None).ConfigureAwait(false)).ShouldHaveSingleItem();
		var renewal = (ISagaTimeoutClaimRenewal)store;

		await Task.Delay(TimeSpan.FromMilliseconds(1500)).ConfigureAwait(false);
		(await renewal.TryRenewClaimAsync(claim, CancellationToken.None).ConfigureAwait(false)).ShouldBeTrue();
		await Task.Delay(TimeSpan.FromMilliseconds(1500)).ConfigureAwait(false);

		(await store.ClaimDueTimeoutsAsync(DateTimeOffset.UtcNow, 1, CancellationToken.None).ConfigureAwait(false))
			.ShouldBeEmpty("three seconds after the claim, the renewed lease (restarted at 1.5s) has not run out");

		await Task.Delay(TimeSpan.FromMilliseconds(2500)).ConfigureAwait(false);
		var reclaimed = (await store.ClaimDueTimeoutsAsync(DateTimeOffset.UtcNow, 1, CancellationToken.None).ConfigureAwait(false))
			.ShouldHaveSingleItem("liveness: a renewed lease still expires, so a stalled processor's timeout is recovered");
		(await renewal.TryRenewClaimAsync(claim, CancellationToken.None).ConfigureAwait(false))
			.ShouldBeFalse("the original claim was superseded by the re-claim and must not be renewable");
		(await store.MarkDeliveredAsync(reclaimed, CancellationToken.None).ConfigureAwait(false))
			.ShouldBe(SagaTimeoutRetirementOutcome.Retired);
	}

	[Theory]
	[InlineData("dbo")]
	[InlineData("other")]
	public async Task ProvisionTheDefaultTimeoutTableUnderTheDeclaredOwnerRegardlessOfLoginDefault(string defaultSchema)
	{
		_fixture.DockerAvailable.ShouldBeTrue("Real SQL Server provisioning is never skipped.");
		await _fixture.EnsureInitializedAsync().ConfigureAwait(false);
		var database = "TimeoutOwner_" + Guid.NewGuid().ToString("N");
		var databaseConnection = new SqlConnectionStringBuilder(_fixture.ConnectionString) { InitialCatalog = database }.ConnectionString;
		var created = false;
		Exception? primaryFailure = null;
		try
		{
			await ChangeOwnedDatabaseAsync(_fixture.ConnectionString, database, create: true).ConfigureAwait(false);
			created = true;
			await using (var administrator = new SqlConnection(databaseConnection))
			{
				await administrator.OpenAsync().ConfigureAwait(false);
				const string setup = """
					EXEC(N'CREATE SCHEMA other AUTHORIZATION dbo');
					IF @DefaultSchema=N'dbo'
					 EXEC(N'CREATE USER TimeoutProvisioner WITHOUT LOGIN WITH DEFAULT_SCHEMA=dbo');
					ELSE IF @DefaultSchema=N'other'
					 EXEC(N'CREATE USER TimeoutProvisioner WITHOUT LOGIN WITH DEFAULT_SCHEMA=other');
					ELSE THROW 51001,'Unexpected owned fixture schema.',1;
					GRANT CREATE TABLE TO TimeoutProvisioner;
					GRANT ALTER ON SCHEMA::dbo TO TimeoutProvisioner;
					GRANT ALTER ON SCHEMA::other TO TimeoutProvisioner;
					""";
				await using var setupCommand = new SqlCommand(setup, administrator);
				setupCommand.Parameters.AddWithValue("@DefaultSchema", defaultSchema);
				await setupCommand.ExecuteNonQueryAsync().ConfigureAwait(false);
			}

			SqlException? provisioningFailure = null;
			await using (var subject = new SqlConnection(databaseConnection))
			{
				await subject.OpenAsync().ConfigureAwait(false);
				const string impersonate = """
					EXECUTE AS USER=N'TimeoutProvisioner';
					SELECT USER_NAME(), SCHEMA_NAME(),
					 (SELECT default_schema_name FROM sys.database_principals WHERE name=USER_NAME()),
					 HAS_PERMS_BY_NAME(DB_NAME(),N'DATABASE',N'CREATE TABLE'),
					 HAS_PERMS_BY_NAME(N'dbo',N'SCHEMA',N'ALTER'),
					 HAS_PERMS_BY_NAME(N'other',N'SCHEMA',N'ALTER'), IS_MEMBER(N'db_owner');
					""";
				await using (var preconditions = new SqlCommand(impersonate, subject))
				await using (var reader = await preconditions.ExecuteReaderAsync().ConfigureAwait(false))
				{
					(await reader.ReadAsync().ConfigureAwait(false)).ShouldBeTrue();
					reader.GetString(0).ShouldBe("TimeoutProvisioner");
					reader.GetString(1).ShouldBe(defaultSchema);
					reader.GetString(2).ShouldBe(defaultSchema);
					reader.GetInt32(3).ShouldBe(1);
					reader.GetInt32(4).ShouldBe(1);
					reader.GetInt32(5).ShouldBe(1);
					reader.GetInt32(6).ShouldBe(0);
				}

				try
				{
					await SqlServerSagaTimeoutStoreContainerFixture.ExecuteShippedSchemaAsync(subject, CancellationToken.None).ConfigureAwait(false);
				}
				catch (SqlException exception)
				{
					provisioningFailure = exception;
				}
				finally
				{
					await using var revert = new SqlCommand("REVERT;", subject);
					await revert.ExecuteNonQueryAsync().ConfigureAwait(false);
				}
			}

			await using var observer = new SqlConnection(databaseConnection);
			await observer.OpenAsync().ConfigureAwait(false);
			const string catalog = """
				SELECT
				 (SELECT COUNT(*) FROM sys.tables WHERE schema_id=SCHEMA_ID(N'dbo') AND name=N'SagaTimeouts'),
				 (SELECT COUNT(*) FROM sys.tables WHERE schema_id<>SCHEMA_ID(N'dbo') AND name=N'SagaTimeouts'),
				 (SELECT COUNT(*) FROM sys.extended_properties WHERE class=1 AND major_id=OBJECT_ID(N'dbo.SagaTimeouts')
				   AND minor_id=0 AND name=N'Excalibur.TimeoutFailureTarget'
				   AND TRY_CONVERT(uniqueidentifier,value)<>CONVERT(uniqueidentifier,'00000000-0000-0000-0000-000000000000')),
				 COALESCE((SELECT STRING_AGG(name,N',') WITHIN GROUP(ORDER BY name COLLATE Latin1_General_BIN2) FROM sys.indexes
				   WHERE object_id=OBJECT_ID(N'dbo.SagaTimeouts') AND is_primary_key=0 AND is_disabled=0),N'');
				""";
			await using var catalogCommand = new SqlCommand(catalog, observer);
			await using var actual = await catalogCommand.ExecuteReaderAsync().ConfigureAwait(false);
			(await actual.ReadAsync().ConfigureAwait(false)).ShouldBeTrue();
			var dboTables = actual.GetInt32(0);
			var otherTables = actual.GetInt32(1);
			var stamps = actual.GetInt32(2);
			var indexes = actual.GetString(3);
			provisioningFailure.ShouldBeNull($"Preconditions passed; independent catalog dbo={dboTables}, other={otherTables}, stamps={stamps}, indexes={indexes}.");
			dboTables.ShouldBe(1);
			otherTables.ShouldBe(0);
			stamps.ShouldBe(1);
			indexes.ShouldBe("IX_SagaTimeouts_DueAt_ClaimedAt,IX_SagaTimeouts_TenantId_SagaId,IX_SagaTimeouts_TenantId_SagaId_TimeoutId,IX_TimeoutFailureHeld");
		}
		catch (Exception exception)
		{
			primaryFailure = exception;
			throw;
		}
		finally
		{
			try
			{
				using var ownPool = new SqlConnection(databaseConnection);
				SqlConnection.ClearPool(ownPool);
				if (created)
				{
					await ChangeOwnedDatabaseAsync(_fixture.ConnectionString, database, create: false).ConfigureAwait(false);
				}
			}
			catch (Exception cleanupFailure) when (primaryFailure is not null)
			{
				primaryFailure.Data["TimeoutOwnerCleanupFailure"] = cleanupFailure;
			}
		}
	}

	private static async Task ChangeOwnedDatabaseAsync(string connectionString, string database, bool create)
	{
		database.StartsWith("TimeoutOwner_", StringComparison.Ordinal).ShouldBeTrue();
		Guid.TryParseExact(database["TimeoutOwner_".Length..], "N", out _).ShouldBeTrue();
		await using var connection = new SqlConnection(new SqlConnectionStringBuilder(connectionString) { InitialCatalog = "master" }.ConnectionString);
		await connection.OpenAsync().ConfigureAwait(false);
		const string sql = """
			DECLARE @Sql nvarchar(max);
			IF @Create=1 SET @Sql=N'CREATE DATABASE '+QUOTENAME(@Database);
			ELSE IF DB_ID(@Database) IS NOT NULL SET @Sql=N'ALTER DATABASE '+QUOTENAME(@Database)+N' SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE '+QUOTENAME(@Database);
			IF @Sql IS NOT NULL EXEC sys.sp_executesql @Sql;
			""";
		await using var command = new SqlCommand(sql, connection);
		command.Parameters.AddWithValue("@Database", database);
		command.Parameters.AddWithValue("@Create", create);
		await command.ExecuteNonQueryAsync().ConfigureAwait(false);
	}

	/// <inheritdoc/>
	protected override Task CleanupAsync() => _fixture.CleanupTableAsync();

	#region Kit arms — one attributed wrapper per arm; the kit itself carries no test attributes.

	/// <summary>SAFETY: the store never returns more than the batch size it was given.</summary>
	[Fact]
	public Task ClaimDueTimeoutsAsync_ReturnsAtMostBatchSize_WhenMoreTimeoutsAreDue_Test() =>
		ClaimDueTimeoutsAsync_ReturnsAtMostBatchSize_WhenMoreTimeoutsAreDue();

	/// <summary>LIVENESS: the store fills the batch when at least that many timeouts are due.</summary>
	[Fact]
	public Task ClaimDueTimeoutsAsync_ReturnsExactlyBatchSize_WhenAtLeastThatManyAreDue_Test() =>
		ClaimDueTimeoutsAsync_ReturnsExactlyBatchSize_WhenAtLeastThatManyAreDue();

	/// <summary>A claim is a lease: a second claimer never receives an already-claimed timeout.</summary>
	[Fact]
	public Task ClaimDueTimeoutsAsync_DoesNotReturnAnAlreadyClaimedTimeout_Test() =>
		ClaimDueTimeoutsAsync_DoesNotReturnAnAlreadyClaimedTimeout();

	/// <summary>The lease holds under concurrency: each due timeout is claimed exactly once.</summary>
	[Fact]
	public Task ClaimDueTimeoutsAsync_UnderConcurrentClaimers_ClaimsEachDueTimeoutExactlyOnce_Test() =>
		ClaimDueTimeoutsAsync_UnderConcurrentClaimers_ClaimsEachDueTimeoutExactlyOnce();

	/// <summary>A non-positive batch size is refused, not read as an unbounded drain.</summary>
	[Fact]
	public Task ClaimDueTimeoutsAsync_RejectsNonPositiveBatchSize_Test() =>
		ClaimDueTimeoutsAsync_RejectsNonPositiveBatchSize();

	/// <summary>A timeout that is not yet due is never claimed.</summary>
	[Fact]
	public Task ClaimDueTimeoutsAsync_DoesNotClaimTimeoutsThatAreNotYetDue_Test() =>
		ClaimDueTimeoutsAsync_DoesNotClaimTimeoutsThatAreNotYetDue();

	/// <summary>A future timeout stays unclaimable whatever offset expressed it.</summary>
	[Fact]
	public Task ClaimDueTimeoutsAsync_DoesNotClaimAFutureTimeout_ExpressedInAWesternOffset_Test() =>
		ClaimDueTimeoutsAsync_DoesNotClaimAFutureTimeout_ExpressedInAWesternOffset();

	/// <summary>An overdue timeout stays claimable whatever offset expressed it.</summary>
	[Fact]
	public Task ClaimDueTimeoutsAsync_ClaimsAnOverdueTimeout_ExpressedInAnEasternOffset_Test() =>
		ClaimDueTimeoutsAsync_ClaimsAnOverdueTimeout_ExpressedInAnEasternOffset();

	/// <summary>Renewing the current claim leaves it leased and retirable by that same claim.</summary>
	[Fact]
	public Task TryRenewClaimAsync_RenewsTheCurrentClaim_AndLeavesItRetirable_Test() =>
		TryRenewClaimAsync_RenewsTheCurrentClaim_AndLeavesItRetirable();

	/// <summary>Renewal is conditional on the claim token, and refused once the timeout is retired.</summary>
	[Fact]
	public Task TryRenewClaimAsync_RefusesAClaimThatIsNotTheCurrentOne_Test() =>
		TryRenewClaimAsync_RefusesAClaimThatIsNotTheCurrentOne();

	/// <summary>Fails if this suite leaves a kit arm unwired, so an arm added later cannot silently never run.</summary>
	[Fact]
	public Task ConformanceSuite_ShouldWireEveryArm_Test() => ConformanceSuite_ShouldWireEveryArm();

	#endregion
}
