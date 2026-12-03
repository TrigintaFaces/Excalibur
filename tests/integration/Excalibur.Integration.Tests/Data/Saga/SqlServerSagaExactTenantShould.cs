// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Data;
using Excalibur.Dispatch;
using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.Serialization;
using Excalibur.Saga.SqlServer;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Excalibur.Integration.Tests.Data.Saga;

[Trait("Category", "Integration")]
[Trait("Component", "Saga")]
[Trait("Database", "SqlServer")]
[Trait("Pattern", "STORE")]
[Collection("SqlServer SagaStore Integration Tests")]
public sealed class SqlServerSagaExactTenantShould(SqlServerSagaStoreContainerFixture fixture)
	: IClassFixture<SqlServerSagaStoreContainerFixture>
{
	private const string Owner = "tenantA";

	// "tenantA " cannot be AUTHORED through the store any more (every tenant door refuses surrounding whitespace),
	// so for that alias the neighbor's rows are planted with the raw client and the unpadded tenant is the caller.
	// The SQL property is the same one: SQL Server pads the shorter operand of '=', so the store's predicate for
	// "tenantA" matches a stored "tenantA " row unless its length term holds. "TENANTA" still runs both directions.
	[Theory]
	[InlineData("tenantA ")]
	[InlineData("TENANTA")]
	public async Task Refuse_alias_matching_version_overwrite(string alias)
	{
		await InitializeAsync().ConfigureAwait(false);
		var (victimTenant, intruderTenant) = IsPadded(alias) ? (alias, Owner) : (Owner, alias);
		var intruder = Create(intruderTenant);
		var state = new ExactTenantState { TenantId = victimTenant, Payload = "victim" };
		var version = await PlantAsync(victimTenant, state).ConfigureAwait(false);
		version.ShouldBeGreaterThan(0);
		await Should.ThrowAsync<ConcurrencyException>(() => intruder.SaveAsync(
			new ExactTenantState { SagaId = state.SagaId, TenantId = intruderTenant, Version = version, Payload = "intruder" },
			CancellationToken.None)).ConfigureAwait(false);
		(await CountAsync(victimTenant, state.SagaId, $"[Version] = {version}").ConfigureAwait(false))
			.ShouldBe(1, "the refused save must leave the victim's row at its version");
		(await intruder.LoadAsync<ExactTenantState>(state.SagaId, CancellationToken.None).ConfigureAwait(false)).ShouldBeNull();
		if (IsPadded(victimTenant))
		{
			// Liveness for the caller: its own saga is created and stays updatable beside the neighbor's row. It takes
			// its own id: under the base schema PK_dispatch_sagas is (TenantId, SagaId), and SQL Server pads on key
			// comparison, so "tenantA" and a stored "tenantA " under ONE SagaId are the same key to the engine.
			var own = new ExactTenantState { TenantId = Owner, Payload = "owner" };
			await intruder.SaveAsync(own, CancellationToken.None).ConfigureAwait(false);
			var loaded = await intruder.LoadAsync<ExactTenantState>(own.SagaId, CancellationToken.None).ConfigureAwait(false);
			loaded.ShouldNotBeNull();
			loaded.Payload = "owner-update";
			await intruder.SaveAsync(loaded, CancellationToken.None).ConfigureAwait(false);
			(await intruder.LoadAsync<ExactTenantState>(own.SagaId, CancellationToken.None).ConfigureAwait(false))!
				.Payload.ShouldBe("owner-update");
			(await intruder.LoadAsync<ExactTenantState>(state.SagaId, CancellationToken.None).ConfigureAwait(false)).ShouldBeNull();
			(await CountAsync(victimTenant, state.SagaId, $"[Version] = {version}").ConfigureAwait(false))
				.ShouldBe(1, "the caller's updates must not touch the neighbor's row");
			await Should.ThrowAsync<ArgumentException>(() => Create(alias).SaveAsync(
				new ExactTenantState { TenantId = alias }, CancellationToken.None)).ConfigureAwait(false);
			return;
		}

		var owner = Create(victimTenant);
		var retained = await owner.LoadAsync<ExactTenantState>(state.SagaId, CancellationToken.None).ConfigureAwait(false);
		retained.ShouldNotBeNull();
		retained.Payload.ShouldBe("victim");
		retained.Version.ShouldBe(version);
		retained.Payload = "owner-update";
		await owner.SaveAsync(retained, CancellationToken.None).ConfigureAwait(false);
		(await owner.LoadAsync<ExactTenantState>(state.SagaId, CancellationToken.None).ConfigureAwait(false))!
			.Payload.ShouldBe("owner-update");
	}

	[Theory]
	[InlineData("tenantA ")]
	[InlineData("TENANTA")]
	public async Task Scope_query_summary_and_statistics_by_exact_tenant(string alias)
	{
		await InitializeAsync().ConfigureAwait(false);
		var owner = Create(Owner);
		var a = new ExactTenantState { TenantId = Owner };
		var b = new ExactTenantState { TenantId = alias, Completed = true, CompletedAt = DateTimeOffset.UtcNow.AddDays(-2) };
		await owner.SaveAsync(a, CancellationToken.None).ConfigureAwait(false);
		_ = await PlantAsync(alias, b).ConfigureAwait(false);
		var ownRows = await owner.QuerySagasAsync(new SagaQueryFilter(), CancellationToken.None).ConfigureAwait(false);
		ownRows.Select(row => row.SagaId).ShouldBe(new[] { a.SagaId });
		(await owner.GetSummaryAsync(b.SagaId, CancellationToken.None).ConfigureAwait(false)).ShouldBeNull();
		(await owner.GetSummaryAsync(a.SagaId, CancellationToken.None).ConfigureAwait(false))!.SagaId.ShouldBe(a.SagaId);
		var stats = await owner.GetStatisticsAsync(CancellationToken.None).ConfigureAwait(false);
		stats.TotalCount.ShouldBe(1);
		stats.RunningCount.ShouldBe(1);
		stats.CompletedCount.ShouldBe(0);
		if (IsPadded(alias))
		{
			// The neighbor cannot be a caller; its one completed row is asserted where it is stored.
			(await CountAsync(alias, b.SagaId).ConfigureAwait(false)).ShouldBe(1);
			await Should.ThrowAsync<ArgumentException>(async () => await Create(alias).QuerySagasAsync(new SagaQueryFilter(), CancellationToken.None).ConfigureAwait(false))
				.ConfigureAwait(false);
		}
		else
		{
			var foreign = Create(alias);
			(await owner.QuerySagasAsync(new SagaQueryFilter { TenantId = alias }, CancellationToken.None).ConfigureAwait(false)).ShouldBeEmpty();
			(await foreign.QuerySagasAsync(new SagaQueryFilter(), CancellationToken.None).ConfigureAwait(false))
				.Select(row => row.SagaId).ShouldBe(new[] { b.SagaId });
			(await foreign.GetSummaryAsync(a.SagaId, CancellationToken.None).ConfigureAwait(false)).ShouldBeNull();
			var foreignStats = await foreign.GetStatisticsAsync(CancellationToken.None).ConfigureAwait(false);
			foreignStats.TotalCount.ShouldBe(1);
			foreignStats.CompletedCount.ShouldBe(1);
		}

		var global = await owner.GetAllTenantsStatisticsAsync(CancellationToken.None).ConfigureAwait(false);
		global.TotalCount.ShouldBe(2);
		global.RunningCount.ShouldBe(1);
		global.CompletedCount.ShouldBe(1);
	}

	[Theory]
	[InlineData("tenantA ")]
	[InlineData("TENANTA")]
	public async Task Purge_only_exact_scope_and_keep_explicit_global_purge(string alias)
	{
		await InitializeAsync().ConfigureAwait(false);
		var owner = Create(Owner);
		var threshold = DateTimeOffset.UtcNow.AddDays(-1);
		var a = new ExactTenantState { TenantId = Owner, Completed = true, CompletedAt = threshold.AddDays(-1) };
		var b = new ExactTenantState { TenantId = alias, Completed = true, CompletedAt = threshold.AddDays(-1) };
		await owner.SaveAsync(a, CancellationToken.None).ConfigureAwait(false);
		_ = await PlantAsync(alias, b).ConfigureAwait(false);
		(await owner.PurgeCompletedBeforeAsync(threshold, CancellationToken.None).ConfigureAwait(false)).ShouldBe(1);
		(await owner.LoadAsync<ExactTenantState>(a.SagaId, CancellationToken.None).ConfigureAwait(false)).ShouldBeNull();
		(await CountAsync(alias, b.SagaId).ConfigureAwait(false)).ShouldBe(1, "the scoped purge must not delete the alias tenant's row");
		(await owner.PurgeAllTenantsCompletedBeforeAsync(threshold, CancellationToken.None).ConfigureAwait(false)).ShouldBe(1);
		(await CountAsync(alias, b.SagaId).ConfigureAwait(false)).ShouldBe(0);
	}

	[Theory]
	[InlineData("tenantA ")]
	[InlineData("TENANTA")]
	public async Task Refuse_alias_load(string alias)
	{
		await InitializeAsync().ConfigureAwait(false);
		var (victimTenant, readerTenant) = IsPadded(alias) ? (alias, Owner) : (Owner, alias);
		var state = new ExactTenantState { TenantId = victimTenant, Payload = "victim" };
		_ = await PlantAsync(victimTenant, state).ConfigureAwait(false);
		(await Create(readerTenant).LoadAsync<ExactTenantState>(state.SagaId, CancellationToken.None).ConfigureAwait(false)).ShouldBeNull();
		(await CountAsync(victimTenant, state.SagaId).ConfigureAwait(false)).ShouldBe(1);
		if (IsPadded(alias))
		{
			await Should.ThrowAsync<ArgumentException>(() => Create(alias).LoadAsync<ExactTenantState>(state.SagaId, CancellationToken.None))
				.ConfigureAwait(false);
		}
		else
		{
			(await Create(victimTenant).LoadAsync<ExactTenantState>(state.SagaId, CancellationToken.None).ConfigureAwait(false))!
				.Payload.ShouldBe("victim");
		}
	}

	private static bool IsPadded(string tenant) => !string.Equals(tenant, tenant.Trim(), StringComparison.Ordinal);

	private string SagaTable => $"[{fixture.SchemaName}].[{fixture.TableName}]";

	/// <summary>
	/// Stores <paramref name="state"/> for <paramref name="tenant"/> and returns its persisted version. A padded
	/// tenant is written under a one-off staging tenant and then re-tagged with the raw client.
	/// </summary>
	private async Task<long> PlantAsync(string tenant, ExactTenantState state)
	{
		var writerTenant = IsPadded(tenant) ? "staging-" + Guid.NewGuid().ToString("N") : tenant;
		var writer = Create(writerTenant);
		state.TenantId = writerTenant;
		await writer.SaveAsync(state, CancellationToken.None).ConfigureAwait(false);
		var persisted = await writer.LoadAsync<ExactTenantState>(state.SagaId, CancellationToken.None).ConfigureAwait(false);
		persisted.ShouldNotBeNull();
		if (IsPadded(tenant))
		{
			(await RawPaddedTenant.RetagAsync(fixture.ConnectionString, SagaTable, writerTenant, tenant).ConfigureAwait(false)).ShouldBe(1);
		}

		return persisted.Version;
	}

	private Task<int> CountAsync(string tenant, Guid sagaId, string? and = null) =>
		RawPaddedTenant.CountAsync(fixture.ConnectionString, SagaTable, tenant,
			"[SagaId] = @v" + (and is null ? string.Empty : $" AND {and}"), sagaId);

	private async Task InitializeAsync()
	{
		fixture.DockerAvailable.ShouldBeTrue("Real SQL isolation tests must not skip unavailable infrastructure.");
		await fixture.EnsureInitializedAsync().ConfigureAwait(false);
		await SqlServerExactTenantEvidence.RequireSagaCollationAsync(fixture.ConnectionString).ConfigureAwait(false);
		await fixture.CleanupTableAsync().ConfigureAwait(false);
	}

	private SqlServerSagaStore Create(string tenant) => new(fixture.ConnectionString,
		Options.Create(new SqlServerSagaStoreOptions { SchemaName = fixture.SchemaName, TableName = fixture.TableName }),
		NullLogger<SqlServerSagaStore>.Instance, new DispatchJsonSerializer(), new ExactSqlTenantContext(tenant));

	private sealed class ExactTenantState : SagaState
	{
		public string Payload { get; set; } = string.Empty;
	}
}
