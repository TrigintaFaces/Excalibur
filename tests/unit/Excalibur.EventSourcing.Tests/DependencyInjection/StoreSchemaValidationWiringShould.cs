// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.EventSourcing.DependencyInjection;
using Excalibur.EventSourcing.Postgres.DependencyInjection;
using Excalibur.EventSourcing.SqlServer.DependencyInjection;

using Microsoft.Extensions.Hosting;

namespace Excalibur.EventSourcing.Tests.DependencyInjection;

/// <summary>
/// The check reaches the configured store through the real container and the real decorator chain. Every arm
/// resolves from a built provider: a registration test answers "is it registered", and this owes "does the
/// probe the host will take actually come back from the store the host will use".
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
public sealed class StoreSchemaValidationWiringShould
{
	private const string PostgresConnectionString = "Host=localhost;Database=TestDb;Username=test;Password=test;";
	private const string SqlServerConnectionString = "Server=localhost;Database=TestDb;User Id=test;Password=test;Encrypt=False;";

	[Fact]
	public void Reach_the_postgres_event_store_probe_through_the_real_container()
	{
		using var provider = BuildProvider(builder => builder.UsePostgres(pg => pg.ConnectionString(PostgresConnectionString)));

		var probe = Resolve(provider);

		probe.ShouldNotBeNull();
		probe.SchemaRequirement.Store.ShouldBe("event store");
		probe.SchemaRequirement.Table.ShouldBe("\"public\".\"events\"");
		probe.SchemaRequirement.Columns.ShouldContain("tenant_id");
	}

	[Fact]
	public void Reach_the_sqlserver_event_store_probe_through_the_real_container()
	{
		using var provider = BuildProvider(builder => builder.UseSqlServer(sql => sql.ConnectionString(SqlServerConnectionString)));

		var probe = Resolve(provider);

		probe.ShouldNotBeNull();
		probe.SchemaRequirement.Store.ShouldBe("event store");
		probe.SchemaRequirement.Table.ShouldBe("[dbo].[EventStoreEvents]");
		probe.SchemaRequirement.Columns.ShouldContain("TenantId");
	}

	[Fact]
	public void Reach_the_postgres_snapshot_store_probe_through_the_real_container()
	{
		var services = new ServiceCollection();
		services.AddLogging();
		_ = new ExcaliburEventSourcingBuilder(services)
			.UsePostgres(pg => pg.ConnectionString(PostgresConnectionString));
		_ = services.AddSnapshotStoreSchemaValidation();
		using var provider = services.BuildServiceProvider();

		var probe = Resolve(provider);

		probe.ShouldNotBeNull();
		probe.SchemaRequirement.Store.ShouldBe("snapshot store");
		probe.SchemaRequirement.Columns.ShouldContain("snapshot_id");
	}

	[Fact]
	public void Reach_the_sqlserver_snapshot_store_probe_through_the_real_container()
	{
		var services = new ServiceCollection();
		services.AddLogging();
		_ = new ExcaliburEventSourcingBuilder(services)
			.UseSqlServer(sql => sql.ConnectionString(SqlServerConnectionString));
		_ = services.AddSnapshotStoreSchemaValidation();
		using var provider = services.BuildServiceProvider();

		var probe = Resolve(provider);

		probe.ShouldNotBeNull();
		probe.SchemaRequirement.Store.ShouldBe("snapshot store");
		probe.SchemaRequirement.Columns.ShouldContain("SnapshotId");
	}

	[Fact]
	public void Skip_a_store_that_cannot_verify_its_own_schema_rather_than_refusing_it()
	{
		// The liveness half. A document or in-memory store has no catalog to read, and the honest answer is
		// no probe — not a refusal, and not a silent success claimed on its behalf.
		using var provider = BuildProvider(builder => builder.UseInMemory());

		Resolve(provider).ShouldBeNull();
	}

	[Fact]
	public void Register_the_hosted_service_once_however_many_stores_opt_in()
	{
		var services = new ServiceCollection();
		services.AddLogging();
		_ = new ExcaliburEventSourcingBuilder(services)
			.UsePostgres(pg => pg.ConnectionString(PostgresConnectionString));
		_ = services.AddEventStoreSchemaValidation();
		_ = services.AddSnapshotStoreSchemaValidation();
		_ = services.AddEventStoreSchemaValidation();

		using var provider = services.BuildServiceProvider();

		provider.GetServices<IHostedService>()
			.Count(static hosted => hosted is StoreSchemaValidationHostedService)
			.ShouldBe(1);
	}

	[Fact]
	public void Change_nothing_for_a_host_that_does_not_opt_in()
	{
		var services = new ServiceCollection();
		services.AddLogging();
		_ = new ExcaliburEventSourcingBuilder(services)
			.UsePostgres(pg => pg.ConnectionString(PostgresConnectionString));

		using var provider = services.BuildServiceProvider();

		provider.GetServices<StoreSchemaProbeSource>().ShouldBeEmpty();
		provider.GetServices<IHostedService>()
			.ShouldNotContain(static hosted => hosted is StoreSchemaValidationHostedService);
	}

	private static ServiceProvider BuildProvider(Action<IEventSourcingBuilder> configure)
	{
		var services = new ServiceCollection();
		services.AddLogging();
		configure(new ExcaliburEventSourcingBuilder(services));
		_ = services.AddEventStoreSchemaValidation();
		return services.BuildServiceProvider();
	}

	private static IStoreSchemaProbe? Resolve(IServiceProvider provider) =>
		provider.GetServices<StoreSchemaProbeSource>().ShouldHaveSingleItem().Resolve(provider);
}
