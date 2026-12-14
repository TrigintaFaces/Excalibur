// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Globalization;

using Excalibur.Compliance;
using Excalibur.Compliance.Erasure;
using Excalibur.Dispatch.Integration.Tests.Compliance.Postgres;

using Npgsql;

using Shouldly;

using Tests.Shared.Fixtures;

using PgStore = Excalibur.Compliance.Postgres.Erasure.PostgresErasureStore;
using PgStoreOptions = Excalibur.Compliance.Postgres.Erasure.PostgresErasureStoreOptions;

namespace Excalibur.Dispatch.Integration.Tests.Compliance;

/// <summary>
/// Locks that a freshly provisioned compliance table REFUSES a write that omits the tenant identity,
/// rather than supplying the untenanted sentinel for it.
/// </summary>
/// <remarks>
/// <para>
/// The column was declared <c>NOT NULL DEFAULT '&lt;untenanted sentinel&gt;'</c>. <c>NOT NULL</c> rejects an
/// explicit null, so the framework's own writes were always safe -- they name the column and bind a value.
/// What the default did was accept a write that OMITTED the column, silently storing the reserved marker
/// in the field key handles are derived from.
/// </para>
/// <para>
/// <b>That is the same unknown-becomes-untenanted conversion removed from the erasure scheduler's read
/// path, one layer down and on the write side.</b> The field is documented to hold a real tenant identity
/// -- a single-tenant deployment files as the default tenant identity, which is a real identity rather
/// than a reserved marker -- so the database default supplied the wrong KIND of value, not merely a
/// questionable one.
/// </para>
/// <para>
/// <b>It was also a provider-parity defect.</b> SQL Server's sibling column is <c>NOT NULL</c> with no
/// default, so it already refused the same write. The two providers disagreed about whether an
/// unidentified compliance record can be written at all.
/// </para>
/// <para>
/// <b>Scope of this arm, stated because it is narrower than the heading suggests.</b> These statements are
/// <c>CREATE TABLE IF NOT EXISTS</c>, so they do not alter a table that already exists: a database
/// provisioned before this change keeps its default until an operator drops it. This arm therefore
/// establishes that NEW provisioning is correct, and says nothing about an existing deployment. The
/// migration note carries the one-line <c>ALTER</c> for those.
/// </para>
/// </remarks>
[Collection(ContainerCollections.Postgres)]
[Trait("Component", TestComponents.Compliance)]
[Trait("Infrastructure", TestInfrastructure.Postgres)]
[Trait(TraitNames.Category, TestCategories.Integration)]
public sealed class PostgresTenantIdentityHasNoDefaultShould : IAsyncLifetime
{
	private readonly PostgresFixture _fixture;
	private string _connectionString = string.Empty;
	private readonly string _database = "erasure_owner_" + Guid.NewGuid().ToString("N");
	private readonly string _suffix = Guid.NewGuid().ToString("N")[..8];

	public PostgresTenantIdentityHasNoDefaultShould(PostgresFixture fixture) => _fixture = fixture;

	public async ValueTask InitializeAsync()
	{
		_fixture.DockerAvailable.ShouldBeTrue("Docker/Postgres must be available.");
		await using var connection = new NpgsqlConnection(_fixture.ConnectionString);
		await connection.OpenAsync(TestContext.Current.CancellationToken);
#pragma warning disable CA2100 // Database identifier is generated solely from a GUID, never caller input.
		await using var command = new NpgsqlCommand($"CREATE DATABASE \"{_database}\"", connection);
#pragma warning restore CA2100
		_ = await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
		_connectionString = new NpgsqlConnectionStringBuilder(_fixture.ConnectionString) { Database = _database }.ConnectionString;
	}

	public async ValueTask DisposeAsync()
	{
		if (_connectionString.Length == 0)
		{
			return;
		}

		using (var pooled = new NpgsqlConnection(_connectionString))
		{
			NpgsqlConnection.ClearPool(pooled);
		}

		await using var connection = new NpgsqlConnection(_fixture.ConnectionString);
		await connection.OpenAsync(CancellationToken.None);
#pragma warning disable CA2100 // Database identifier is generated solely from a GUID, never caller input.
		await using var command = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{_database}\" WITH (FORCE)", connection);
#pragma warning restore CA2100
		_ = await command.ExecuteNonQueryAsync(CancellationToken.None);
	}

	/// <summary>
	/// SAFETY: an INSERT omitting the tenant identity is refused by the engine.
	/// </summary>
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task RefuseAWriteThatOmitsTheTenantIdentity(bool useShippedScripts)
	{
		_fixture.DockerAvailable.ShouldBeTrue(
			"Docker/Postgres must be available - the column default is a property of the engine's catalogue "
			+ "and this lock must never be skipped.");

		var ct = TestContext.Current.CancellationToken;
		var table = useShippedScripts ? "erasure_requests" : "erasure_requests_nodefault_" + _suffix;
		await ProvisionAsync(table, useShippedScripts, ct);

		// LIVENESS FIRST, and it is load-bearing: it proves the table exists and accepts a well-formed
		// write. Without it, a provisioning failure would make the refusal below pass for the wrong reason
		// -- every INSERT fails against a table that is not there.
		_ = await InsertAsync(table, tenantId: "tenant-alpha", ct);

		var omitted = await Should.ThrowAsync<PostgresException>(
			() => InsertOmittingTenantAsync(table, ct));

		omitted.ColumnName.ShouldBe("tenant_id");
		omitted.SqlState.ShouldBe(
			PostgresErrorCodes.NotNullViolation,
			"omitting the tenant identity must violate NOT NULL. While the column carried DEFAULT the "
			+ "untenanted sentinel, this write SUCCEEDED and stored a reserved marker in the field key "
			+ "handles are derived from -- so an unidentified record became an untenanted one, silently.");
	}

	/// <summary>
	/// LIVENESS: the sentinel is still accepted when a caller RECORDS it deliberately.
	/// </summary>
	/// <remarks>
	/// Removing the default must not make the sentinel unwritable. It is a legitimate recorded identity for
	/// a host that has no tenancy, and the erasure scheduler accepts it; only an ABSENT identity is
	/// refused. Without this arm, replacing the default with a CHECK that rejects the sentinel outright
	/// would pass the safety arm above and break every untenanted host.
	/// </remarks>
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task StillAcceptTheSentinelWhenItIsRecordedDeliberately(bool useShippedScripts)
	{
		_fixture.DockerAvailable.ShouldBeTrue("Docker/Postgres must be available.");

		var ct = TestContext.Current.CancellationToken;
		var table = useShippedScripts ? "erasure_requests" : "erasure_requests_sentinel_" + _suffix;
		await ProvisionAsync(table, useShippedScripts, ct);

		// Count by the id THIS arm wrote. Automatic provisioning already stores a row of its own -- SaveRequestAsync
		// under an untenanted context writes the sentinel EXPLICITLY, which is itself why removing the
		// column default is safe -- so a tenant-wide count measures that row too and reads 2.
		var written = await InsertAsync(table, tenantId: TenantScope.UntenantedSentinel, ct);

		(await CountAsync(table, TenantScope.UntenantedSentinel, written, ct)).ShouldBe(
			1,
			"a deliberately recorded sentinel is a legitimate identity for an untenanted host. Only an "
			+ "omitted identity is refused, and conflating the two would break every such host.");
	}

	private async Task ProvisionAsync(string table, bool useShippedScripts, CancellationToken ct)
	{
		if (useShippedScripts)
		{
			await ShippedCompliancePostgresSchema.EnsureCreatedAsync(_connectionString, ct);
			return;
		}

		var store = new PgStore(
			Microsoft.Extensions.Options.Options.Create(new PgStoreOptions
			{
				ConnectionString = _connectionString,
				SchemaName = "compliance",
				RequestsTableName = table,
				CertificatesTableName = "erasure_certificates_nd_" + _suffix,
				DestroyedKeysTableName = "erasure_destroyed_keys_nd_" + _suffix,
				MintedKeysTableName = "erasure_minted_keys_nd_" + _suffix,
				CommandTimeoutSeconds = 30,
				AutoCreateSchema = true,
			}),
			ConformanceDataSubjectHasher.Instance,
			EnabledTestLogger.Create<PgStore>(),
			UntenantedContext.Instance,
			tenantContextOptions: Microsoft.Extensions.Options.Options.Create(new TenantContextOptions()));

		await store.SaveRequestAsync(
			new ErasureRequest
			{
				RequestId = Guid.NewGuid(),
				DataSubjectId = "subject-" + Guid.NewGuid().ToString("N"),
				IdType = DataSubjectIdType.UserId,
				LegalBasis = ErasureLegalBasis.DataSubjectRequest,
				RequestedBy = "tester",
			},
			DateTimeOffset.UtcNow.AddDays(7),
			ct);
	}

	// CA2100 is suppressed for these three statements and nowhere else. A TABLE NAME is an identifier, and
	// no engine accepts a parameter in an identifier position, so there is no parameterized form of these
	// statements to prefer. The table name is a GUID suffix minted by this class and no caller supplies it.
	// Every VALUE below is bound as a parameter, which is the part that can be.
#pragma warning disable CA2100

	private async Task<Guid> InsertAsync(string table, string tenantId, CancellationToken ct)
	{
		await using var connection = new NpgsqlConnection(_connectionString);
		await connection.OpenAsync(ct);
		await using var command = connection.CreateCommand();
		command.CommandText =
			$"INSERT INTO compliance.\"{table}\" "
			+ "(request_id, data_subject_id_hash, id_type, tenant_id, tenant_partition, scope, "
			+ " legal_basis_v2, requested_by, requested_at, status, created_at, updated_at) "
			+ "VALUES (@id, 'hash', 1, @tenant, '__untenanted__', 1, 1, 'tester', now(), 1, now(), now());";
		var id = Guid.NewGuid();
		_ = command.Parameters.AddWithValue("id", id);
		_ = command.Parameters.AddWithValue("tenant", tenantId);
		_ = await command.ExecuteNonQueryAsync(ct);
		return id;
	}

	private async Task InsertOmittingTenantAsync(string table, CancellationToken ct)
	{
		await using var connection = new NpgsqlConnection(_connectionString);
		await connection.OpenAsync(ct);
		await using var command = connection.CreateCommand();

		// tenant_id is DELIBERATELY absent from the column list. That is the whole point: NOT NULL already
		// rejected an explicit null, so only an OMISSION could reach the default.
		command.CommandText =
			$"INSERT INTO compliance.\"{table}\" "
			+ "(request_id, data_subject_id_hash, id_type, tenant_partition, scope, "
			+ " legal_basis_v2, requested_by, requested_at, status, created_at, updated_at) "
			+ "VALUES (@id, 'hash', 1, '__untenanted__', 1, 1, 'tester', now(), 1, now(), now());";
		_ = command.Parameters.AddWithValue("id", Guid.NewGuid());
		_ = await command.ExecuteNonQueryAsync(ct);
	}

	private async Task<int> CountAsync(string table, string tenantId, Guid requestId, CancellationToken ct)
	{
		await using var connection = new NpgsqlConnection(_connectionString);
		await connection.OpenAsync(ct);
		await using var command = connection.CreateCommand();
		command.CommandText =
			$"SELECT count(*) FROM compliance.\"{table}\" "
			+ "WHERE tenant_id = @tenant AND request_id = @id;";
		_ = command.Parameters.AddWithValue("id", requestId);
		_ = command.Parameters.AddWithValue("tenant", tenantId);
		var scalar = await command.ExecuteScalarAsync(ct);
		return Convert.ToInt32(scalar, CultureInfo.InvariantCulture);
	}

#pragma warning restore CA2100
}
