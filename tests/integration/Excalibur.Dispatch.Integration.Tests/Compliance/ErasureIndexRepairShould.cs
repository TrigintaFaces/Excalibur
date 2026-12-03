// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Globalization;

using Excalibur.Compliance;
using Excalibur.Compliance.Erasure;

using Microsoft.Data.SqlClient;

using Npgsql;

using Shouldly;

using Tests.Shared.Fixtures;

using PgStore = Excalibur.Compliance.Postgres.Erasure.PostgresErasureStore;
using PgStoreOptions = Excalibur.Compliance.Postgres.Erasure.PostgresErasureStoreOptions;
using SqlStore = Excalibur.Compliance.SqlServer.Erasure.SqlServerErasureStore;
using SqlStoreOptions = Excalibur.Compliance.SqlServer.Erasure.SqlServerErasureStoreOptions;

namespace Excalibur.Dispatch.Integration.Tests.Compliance;

/// <summary>
/// Shared request shape for the index-repair arms.
/// </summary>
internal static class ErasureIndexRepairFixtures
{
	internal static ErasureRequest CreateRequest() => new()
	{
		RequestId = Guid.NewGuid(),
		DataSubjectId = "subject-" + Guid.NewGuid().ToString("N"),
		IdType = DataSubjectIdType.UserId,
		LegalBasis = ErasureLegalBasis.DataSubjectRequest,
		RequestedBy = "tester",
	};
}

/// <summary>
/// Locks that enabling automatic schema creation REPAIRS an enumeration index missing from an existing
/// table -- the Postgres arm, which already behaved correctly and is here as the parity reference.
/// </summary>
/// <remarks>
/// <para>
/// The erasure store cannot find a subject's keys without its enumeration indexes: a key handle is an
/// opaque digest, so an index is the only route from a subject to their handles. Startup refuses an
/// unindexed table rather than silently degrading to a scan, which is correct. The question these arms
/// answer is whether the consumer has any in-product way OUT of that refusal.
/// </para>
/// <para>
/// <b>The two providers did not agree, and the difference was invisible from the options.</b> Postgres
/// issued <c>CREATE INDEX IF NOT EXISTS</c> unconditionally, so it always repaired a dropped index. SQL
/// Server put <c>CREATE INDEX</c> inside its <c>IF OBJECT_ID(...) IS NULL</c> table block, so it could
/// only create the index alongside a brand-new table -- an existing table whose index had been dropped
/// stayed unindexed forever, and the consumer's only recovery was hand-written DDL. Same option name,
/// same documentation, two different recovery stories depending on which provider they picked.
/// </para>
/// <para>
/// This pair is therefore a PARITY lock rather than two independent tests: a provider that regresses to
/// table-guarded index creation reddens here.
/// </para>
/// </remarks>
[Collection(ContainerCollections.Postgres)]
[Trait("Component", TestComponents.Compliance)]
[Trait("Infrastructure", TestInfrastructure.Postgres)]
[Trait(TraitNames.Category, TestCategories.Integration)]
public sealed class PostgresErasureIndexRepairShould
{
	private readonly PostgresFixture _fixture;
	private readonly string _suffix = Guid.NewGuid().ToString("N")[..8];

	public PostgresErasureIndexRepairShould(PostgresFixture fixture) => _fixture = fixture;

	/// <summary>
	/// The reference behaviour: a dropped enumeration index is recreated on the auto-create path.
	/// </summary>
	[Fact]
	public async Task RecreateADroppedEnumerationIndexOnTheAutoCreatePath()
	{
		_fixture.DockerAvailable.ShouldBeTrue(
			"Docker/Postgres must be available - the index catalogue is answered by the engine and this "
			+ "lock must never be skipped.");

		var ct = TestContext.Current.CancellationToken;
		var destroyedTable = "erasure_destroyed_keys_repair_" + _suffix;
		var indexName = "ix_" + destroyedTable + "_request";

		// Provision once, so the table exists WITH its index.
		await ProvisionAsync(destroyedTable, ct);

		// LIVENESS, and it is load-bearing: without it, a drop that never landed on a table that never
		// had the index would satisfy the final assertion for the wrong reason.
		(await IndexExistsAsync(indexName, ct)).ShouldBeTrue(
			"the first provisioning must create the index, or the assertion below cannot tell a REPAIR "
			+ "from a first creation.");

		// Drop it, the way an operator or a partial migration would.
		await ExecuteAsync("DROP INDEX compliance." + indexName + ";", ct);

		(await IndexExistsAsync(indexName, ct)).ShouldBeFalse("the drop must actually have landed.");

		// A FRESH store: initialization is cached per instance, so the same instance would not retry.
		await ProvisionAsync(destroyedTable, ct);

		(await IndexExistsAsync(indexName, ct)).ShouldBeTrue(
			"enabling automatic schema creation must REPAIR a missing enumeration index on an existing "
			+ "table, not merely create one beside a brand-new table.");
	}

	private async Task ProvisionAsync(string destroyedTable, CancellationToken ct)
	{
		var store = new PgStore(
			Microsoft.Extensions.Options.Options.Create(new PgStoreOptions
			{
				ConnectionString = _fixture.ConnectionString,
				SchemaName = "compliance",
				RequestsTableName = "erasure_requests_repair_" + _suffix,
				CertificatesTableName = "erasure_certificates_repair_" + _suffix,
				DestroyedKeysTableName = destroyedTable,
				MintedKeysTableName = "erasure_minted_keys_repair_" + _suffix,
				CommandTimeoutSeconds = 30,
				AutoCreateSchema = true,
			}),
			ConformanceDataSubjectHasher.Instance,
			EnabledTestLogger.Create<PgStore>(),
			UntenantedContext.Instance,
			tenantContextOptions: Microsoft.Extensions.Options.Options.Create(new TenantContextOptions()));

		await store.SaveRequestAsync(
			ErasureIndexRepairFixtures.CreateRequest(), DateTimeOffset.UtcNow.AddDays(7), ct);
	}

	private async Task<bool> IndexExistsAsync(string indexName, CancellationToken ct)
	{
		await using var connection = new NpgsqlConnection(_fixture.ConnectionString);
		await connection.OpenAsync(ct);
		await using var command = connection.CreateCommand();
		command.CommandText =
			"SELECT count(*) FROM pg_indexes WHERE schemaname = 'compliance' AND indexname = @name;";
		_ = command.Parameters.AddWithValue("name", indexName);
		var scalar = await command.ExecuteScalarAsync(ct);
		return Convert.ToInt64(scalar, CultureInfo.InvariantCulture) > 0;
	}

	// CA2100 is suppressed for this one statement and nowhere else. The statement is a DROP INDEX, and
	// an INDEX NAME is an identifier: no database engine accepts a parameter in an identifier position,
	// so there is no parameterized form of this statement to prefer. The value is a GUID suffix minted
	// by this test class and never leaves it -- no caller supplies it. Every statement here that CAN be
	// parameterized is (see the catalogue lookups above, which bind @name and @table).
#pragma warning disable CA2100
	private async Task ExecuteAsync(string sql, CancellationToken ct)
	{
		await using var connection = new NpgsqlConnection(_fixture.ConnectionString);
		await connection.OpenAsync(ct);
		await using var command = connection.CreateCommand();
		command.CommandText = sql;
		_ = await command.ExecuteNonQueryAsync(ct);
	}
#pragma warning restore CA2100
}

/// <summary>
/// The SQL Server arm -- the provider that could NOT repair a dropped index before this change.
/// </summary>
/// <remarks>
/// See <see cref="PostgresErasureIndexRepairShould"/> for why the pair exists. This arm is the one that
/// was RED: <c>CREATE INDEX</c> sat inside the table-existence block, so a consumer whose index had been
/// dropped had no in-product recovery while the Postgres consumer did.
/// </remarks>
[Collection(ContainerCollections.SqlServer)]
[Trait("Component", TestComponents.Compliance)]
[Trait("Infrastructure", TestInfrastructure.SqlServer)]
[Trait(TraitNames.Category, TestCategories.Integration)]
public sealed class SqlServerErasureIndexRepairShould
{
	private readonly SqlServerFixture _fixture;
	private readonly string _suffix = Guid.NewGuid().ToString("N")[..8];

	public SqlServerErasureIndexRepairShould(SqlServerFixture fixture) => _fixture = fixture;

	/// <summary>
	/// The arm that was RED before the create path guarded on the INDEX rather than on the table.
	/// </summary>
	[Fact]
	public async Task RecreateADroppedEnumerationIndexOnTheAutoCreatePath()
	{
		_fixture.DockerAvailable.ShouldBeTrue(
			"Docker/SQL Server must be available - the index catalogue is answered by the engine and this "
			+ "lock must never be skipped.");

		var ct = TestContext.Current.CancellationToken;
		var destroyedTable = "ErasureDestroyedKeysRepair" + _suffix;
		var indexName = "IX_" + destroyedTable + "_Request";

		await ProvisionAsync(destroyedTable, ct);

		(await IndexExistsAsync(indexName, destroyedTable, ct)).ShouldBeTrue(
			"the first provisioning must create the index, or the assertion below cannot tell a REPAIR "
			+ "from a first creation.");

		await ExecuteAsync(
			"DROP INDEX [" + indexName + "] ON [compliance].[" + destroyedTable + "];", ct);

		(await IndexExistsAsync(indexName, destroyedTable, ct)).ShouldBeFalse(
			"the drop must actually have landed.");

		await ProvisionAsync(destroyedTable, ct);

		(await IndexExistsAsync(indexName, destroyedTable, ct)).ShouldBeTrue(
			"this is the arm that was RED. CREATE INDEX sat inside the IF OBJECT_ID(...) IS NULL table "
			+ "block, so it could only ever run alongside a brand-new table -- an existing table with no "
			+ "index stayed unindexed forever while the Postgres sibling repaired itself from the same "
			+ "option.");
	}

	private async Task ProvisionAsync(string destroyedTable, CancellationToken ct)
	{
		var store = new SqlStore(
			Microsoft.Extensions.Options.Options.Create(new SqlStoreOptions
			{
				ConnectionString = _fixture.ConnectionString,
				SchemaName = "compliance",
				RequestsTableName = "ErasureRequestsRepair" + _suffix,
				CertificatesTableName = "ErasureCertificatesRepair" + _suffix,
				DestroyedKeysTableName = destroyedTable,
				MintedKeysTableName = "ErasureMintedKeysRepair" + _suffix,
				CommandTimeoutSeconds = 30,
				AutoCreateSchema = true,
			}),
			ConformanceDataSubjectHasher.Instance,
			EnabledTestLogger.Create<SqlStore>(),
			UntenantedContext.Instance,
			tenantContextOptions: Microsoft.Extensions.Options.Options.Create(new TenantContextOptions()));

		await store.SaveRequestAsync(
			ErasureIndexRepairFixtures.CreateRequest(), DateTimeOffset.UtcNow.AddDays(7), ct);
	}

	private async Task<bool> IndexExistsAsync(string indexName, string table, CancellationToken ct)
	{
		await using var connection = new SqlConnection(_fixture.ConnectionString);
		await connection.OpenAsync(ct);
		await using var command = connection.CreateCommand();

		// object_id is part of the predicate for the same reason the production guard includes it: an
		// index name in SQL Server is unique per TABLE, so matching on name alone would answer about a
		// same-named index on some other table.
		command.CommandText =
			"SELECT count(*) FROM sys.indexes WHERE name = @name AND object_id = OBJECT_ID(@table);";
		_ = command.Parameters.AddWithValue("@name", indexName);
		_ = command.Parameters.AddWithValue("@table", "[compliance].[" + table + "]");
		var scalar = await command.ExecuteScalarAsync(ct);
		return Convert.ToInt32(scalar, CultureInfo.InvariantCulture) > 0;
	}

	// CA2100 is suppressed for this one statement and nowhere else. The statement is a DROP INDEX, and
	// an INDEX NAME is an identifier: no database engine accepts a parameter in an identifier position,
	// so there is no parameterized form of this statement to prefer. The value is a GUID suffix minted
	// by this test class and never leaves it -- no caller supplies it. Every statement here that CAN be
	// parameterized is (see the catalogue lookups above, which bind @name and @table).
#pragma warning disable CA2100
	private async Task ExecuteAsync(string sql, CancellationToken ct)
	{
		await using var connection = new SqlConnection(_fixture.ConnectionString);
		await connection.OpenAsync(ct);
		await using var command = connection.CreateCommand();
		command.CommandText = sql;
		_ = await command.ExecuteNonQueryAsync(ct);
	}
#pragma warning restore CA2100
}
