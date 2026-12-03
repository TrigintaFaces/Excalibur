// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.EventSourcing;
using Excalibur.EventSourcing.Projections;
using Excalibur.EventSourcing.SqlServer;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Integration.Tests.Data.EventStore;

/// <summary>
/// LIVENESS on a real SQL Server: recovery of a positioned projection reads the positions the store
/// allocated from its per-aggregate load, and advances the row to the last of them.
/// </summary>
/// <remarks>
/// The partner of the unit arm that refuses recovery over a store reporting no position. That refusal is
/// only safe if a store that does allocate positions still reports them on the per-aggregate path; this
/// is where that is measured, against the store's own registration and its real position column.
/// </remarks>
[Collection(SqlServerEventStoreTestCollection.CollectionName)]
[Trait("Category", "Integration")]
[Trait("Component", "EventStore")]
[Trait("Database", "SqlServer")]
public sealed class SqlServerProjectionRecoveryPositionShould(SqlServerEventStoreContainerFixture fixture)
	: IClassFixture<SqlServerEventStoreContainerFixture>
{
	private const string AggregateType = "RecoveryPositionOrder";

	[Fact]
	public async Task AdvanceTheRowToThePositionTheStoreAllocated()
	{
		fixture.DockerAvailable.ShouldBeTrue("Recovery position evidence requires a real SQL Server; never skip.");
		await fixture.EnsureInitializedAsync().ConfigureAwait(false);

		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddInMemoryProjectionStore<CountView>();
		_ = services.AddExcalibur(x => x.AddEventSourcing(es =>
		{
			_ = es.UseSqlServer(sql => _ = sql
				.ConnectionString(fixture.ConnectionString)
				.EventStoreSchema(fixture.SchemaName)
				.EventStoreTable(fixture.TableName));
			_ = es.RegisterEventTypes(typeof(Counted));
			_ = es.AddProjection<CountView>(p => p.Async().When<Counted>((view, _) => view.Count++));
		}));
		await using var provider = services.BuildServiceProvider();
		_ = provider.ValidateStartupGates();

		var aggregateId = $"order-{Guid.NewGuid():N}";
		var store = provider.GetRequiredKeyedService<IEventStore>("default");
		var appended = await store.AppendAsync(
			aggregateId, AggregateType, [new Counted(), new Counted()], -1, CancellationToken.None).ConfigureAwait(false);
		appended.Success.ShouldBeTrue();
		appended.LastEventPosition.ShouldNotBeNull("SQL Server allocates global positions");

		await provider.GetRequiredService<IProjectionRecovery>()
			.ReapplyAsync<CountView>(aggregateId, AggregateType, CancellationToken.None).ConfigureAwait(false);

		var projections = provider.GetRequiredService<IProjectionStore<CountView>>();
		var positioned = (IPositionedProjectionStore<CountView>)projections.GetService(typeof(IPositionedProjectionStore<CountView>))!;
		var (view, position) = await positioned.GetWithPositionAsync(aggregateId, CancellationToken.None).ConfigureAwait(false);
		view.ShouldNotBeNull().Count.ShouldBe(2);
		position.ExpectedPositionOrNull.ShouldBe(
			appended.LastEventPosition,
			"recovery must write the position the store allocated, so the live processor can advance the row");
	}

	[MessageName("Tests.Integration.RecoveryPosition.Counted")]
	internal sealed record Counted : DomainEvent;

	internal sealed class CountView
	{
		public int Count { get; set; }
	}
}
