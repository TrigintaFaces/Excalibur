// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Dapper;

using Excalibur.EventSourcing;
using Excalibur.EventSourcing.Postgres;
using Excalibur.Testing.Conformance;

using Microsoft.Extensions.Logging.Abstractions;

using Npgsql;

using Tests.Shared.Fixtures;

namespace Excalibur.Dispatch.Integration.Tests.Observability.Projections;

/// <summary>
/// Runs the positioned-projection conformance kit against a REAL PostgreSQL server.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why this cannot be a unit test.</b> Every arm in the kit is about what the ENGINE does when two
/// writers collide. The store expresses its condition as a single CTE whose UPDATE arm carries the
/// position predicate and whose INSERT arm is guarded on the caller having claimed absence; whether that
/// statement actually refuses the write it should refuse is a property of PostgreSQL, not of our C#. A
/// mocked connection returns whatever it was told and would certify a broken predicate.
/// </para>
/// <para>
/// Each run gets its own table, because several arms assert on a projection being absent and the
/// container is shared across the collection.
/// </para>
/// </remarks>
[IntegrationTest]
[Collection(ContainerCollections.Postgres)]
[Trait("Infrastructure", TestInfrastructure.Postgres)]
[Trait(TraitNames.Category, TestCategories.Integration)]
[Trait(TraitNames.Component, TestComponents.Core)]
public sealed class PostgresPositionedProjectionConformanceTests : PositionedProjectionDestinationConformanceTestKit
{
	private const string ConformanceTenantId = "tenant-positioned-conformance";

	private readonly PostgresFixture _fixture;
	private readonly string _tableName = $"positioned_projection_{Guid.NewGuid():N}";

	public PostgresPositionedProjectionConformanceTests(PostgresFixture fixture) => _fixture = fixture;

    [Fact]
    public async Task ReadAnExactNextGenerationWithoutMovingTheWriter()
    {
        var store = await CreateStoreAsync();
        var next = await CreateNextGenerationStoreAsync();
        await next.UpsertAsync("reader-row", new ConformanceProjectionNextGeneration { Id = "reader-row", Total = 37 }, CancellationToken.None);
        var destination = ((IProjectionDestinationIdentity)next.GetService(typeof(IProjectionDestinationIdentity))!).Identity;
        var factory = (IProjectionGenerationReaderFactory<ConformanceProjection>)store.GetService(typeof(IProjectionGenerationReaderFactory<ConformanceProjection>))!;
        await using var reader = factory.OpenReader(destination);
        (await reader.GetDestinationScopeAsync(CancellationToken.None)).ShouldNotBeNull();
        (await reader.GetByIdAsync("reader-row", CancellationToken.None))!.Total.ShouldBe(37);
        (await reader.QueryAsync(null, null, CancellationToken.None)).ShouldHaveSingleItem().Total.ShouldBe(37);
        (await reader.CountAsync(null, CancellationToken.None)).ShouldBe(1);
        (await store.GetByIdAsync("reader-row", CancellationToken.None)).ShouldBeNull();
    }
    [Fact]
    public async Task GateCutoverAndRouteAllReadsToTheSelectedGeneration() =>
        await GenerationRoutingAcceptance.VerifyAsync(await CreateStoreAsync(), await CreateNextGenerationStoreAsync());
	/// <summary>Wires the kit's own completeness check, which names any arm this suite forgot.</summary>
	/// <returns>A task representing the check.</returns>
	[Fact]
	public Task ConformanceSuite_ShouldWireEveryArm_Test() => ConformanceSuite_ShouldWireEveryArm();

	[Fact]
	public Task Create_when_nothing_is_stored_Test() => Create_when_nothing_is_stored();

	[Fact]
	public Task Refuse_a_late_starter_that_claims_absence_Test() => Refuse_a_late_starter_that_claims_absence();

	[Fact]
	public Task Refuse_a_row_that_carries_no_position_Test() => Refuse_a_row_that_carries_no_position();

	// The liveness half of the pair above, and what makes that refusal legitimate rather than a stall:
	// without it the refusal is satisfied by a store that refuses everything.
	[Fact]
	public Task Rebuild_repairs_a_row_that_carries_no_position_Test() =>
		Rebuild_repairs_a_row_that_carries_no_position();

	// The READ side of the two no-number states. Both writes are refused; what differs is which state
	// the row reads back as -- UNPLACEABLE here, UNNUMBERED above -- and a store that dropped the
	// position instead of recording the sentinel passes the refusal and fails this.
	[Fact]
	public Task Refuse_to_adopt_a_row_an_unconditional_write_left_unplaceable_Test() =>
		Refuse_to_adopt_a_row_an_unconditional_write_left_unplaceable();

	[Fact]
	public Task Advance_from_the_position_it_read_Test() => Advance_from_the_position_it_read();

	[Fact]
	public Task Refuse_a_stale_expected_position_Test() => Refuse_a_stale_expected_position();

	[Fact]
	public Task Refuse_a_position_that_does_not_advance_Test() => Refuse_a_position_that_does_not_advance();

	[Fact]
	public Task Report_a_deleted_projection_as_vanished_without_recreating_it_Test() =>
		Report_a_deleted_projection_as_vanished_without_recreating_it();

	[Fact]
	public Task Admit_exactly_one_of_two_writers_racing_from_one_read_Test() =>
		Admit_exactly_one_of_two_writers_racing_from_one_read();

	[Fact]
	public Task Invalidate_the_position_when_an_unconditional_write_replaces_the_state_Test() =>
		Invalidate_the_position_when_an_unconditional_write_replaces_the_state();

	[Fact]
	public Task Read_the_state_and_its_position_as_one_observation_Test() =>
		Read_the_state_and_its_position_as_one_observation();

	/// <summary>
	/// The RE-FOLD arms. Erasure mutates events in place, so the fold beneath a position changes while
	/// the position stays fixed — a state transition the advancing write cannot express.
	/// </summary>
	/// <returns>A task representing the arm.</returns>
	[Fact]
	public Task Refold_the_state_at_the_position_the_row_already_holds_Test() =>
		Refold_the_state_at_the_position_the_row_already_holds();

	/// <summary>Refuses a re-fold the row moved out from under.</summary>
	/// <returns>A task representing the arm.</returns>
	[Fact]
	public Task Refuse_a_refold_when_the_row_advanced_after_the_read_Test() =>
		Refuse_a_refold_when_the_row_advanced_after_the_read();

	/// <summary>Refuses a re-fold naming a position the row does not hold.</summary>
	/// <returns>A task representing the arm.</returns>
	[Fact]
	public Task Refuse_a_refold_at_a_position_the_row_does_not_hold_Test() =>
		Refuse_a_refold_at_a_position_the_row_does_not_hold();

	/// <summary>An unpositioned row is terminal, not retryable.</summary>
	/// <returns>A task representing the arm.</returns>
	[Fact]
	public Task Report_requires_rebuild_for_a_row_with_no_established_position_Test() =>
		Report_requires_rebuild_for_a_row_with_no_established_position();

	// The UNNUMBERED half of the pair above: that arm drives the row through the blind surface, this one
	// writes a complete fold with no number. A store discriminating on == Unplaceable rather than
	// != Positioned passes one and fails the other.
	[Fact]
	public Task Report_requires_rebuild_for_a_refold_against_an_unnumbered_row_Test() =>
		Report_requires_rebuild_for_a_refold_against_an_unnumbered_row();

	/// <summary>A repeated re-fold leaves the row identical.</summary>
	/// <returns>A task representing the arm.</returns>
	[Fact]
	public Task Apply_the_same_refold_twice_without_changing_the_result_Test() =>
		Apply_the_same_refold_twice_without_changing_the_result();

	/// <summary>A re-fold must never resurrect a row erasure deleted.</summary>
	/// <returns>A task representing the arm.</returns>
	[Fact]
	public Task Report_a_refold_against_an_absent_row_as_vanished_without_creating_it_Test() =>
		Report_a_refold_against_an_absent_row_as_vanished_without_creating_it();

	/// <summary>A negative position is refused at the entry point, not stored.</summary>
	/// <returns>A task representing the arm.</returns>
	[Fact]
	public Task Refuse_a_negative_position_argument_Test() => Refuse_a_negative_position_argument();

	/// <summary>A rebuild must never resurrect a row an erasure deleted.</summary>
	/// <returns>A task representing the arm.</returns>
	[Fact]
	public Task Rebuild_must_not_resurrect_a_deleted_row_Test() => Rebuild_must_not_resurrect_a_deleted_row();

	[Fact]
	public Task Clear_removes_every_live_row_and_keeps_retirement_Test() => Clear_removes_every_live_row_and_keeps_retirement();

	[Fact]
	public Task Accept_a_fresh_insert_after_a_clear_Test() => Accept_a_fresh_insert_after_a_clear();

	[Fact]
	public Task Refuse_a_clear_under_a_stale_fencing_token_Test() => Refuse_a_clear_under_a_stale_fencing_token();

	[Fact]
	public Task Admit_a_clear_under_the_current_or_a_newer_fencing_token_Test() => Admit_a_clear_under_the_current_or_a_newer_fencing_token();

	[Fact]
	public Task Refuse_a_rebuild_write_under_a_stale_fencing_token_Test() => Refuse_a_rebuild_write_under_a_stale_fencing_token();

	[Fact]
	public Task Admit_a_rebuild_write_under_the_current_or_a_newer_fencing_token_Test() => Admit_a_rebuild_write_under_the_current_or_a_newer_fencing_token();

	[Fact]
	public Task Refuse_a_rebuild_write_into_a_destination_with_no_fence_record_Test() => Refuse_a_rebuild_write_into_a_destination_with_no_fence_record();


	/// <summary>The store states which destination it is configured against.</summary>
	/// <returns>A task representing the arm.</returns>
	[Fact]
	public Task Advertise_the_destination_it_is_configured_against_Test() =>
		Advertise_the_destination_it_is_configured_against();

	/// <summary>A generation reader reports one storage scope through both of its members.</summary>
	/// <returns>A task representing the arm.</returns>
	[Fact]
	public Task Report_one_storage_scope_through_both_generation_reader_members_Test() =>
		Report_one_storage_scope_through_both_generation_reader_members();

	/// <summary>Moving the configured destination changes the identity the store advertises.</summary>
	/// <returns>A task representing the arm.</returns>
	[Fact]
	public Task Change_the_identity_when_the_configured_destination_moves_Test() =>
		Change_the_identity_when_the_configured_destination_moves();

	/// <summary>A declared generation resolves a destination of its own, carrying its generation segment.</summary>
	/// <returns>A task representing the arm.</returns>
	[Fact]
	public Task Resolve_a_distinct_destination_for_the_next_generation_Test() =>
		Resolve_a_distinct_destination_for_the_next_generation();

	/// <summary>The previous generation keeps serving its own documents while the next one builds.</summary>
	/// <returns>A task representing the arm.</returns>
	[Fact]
	public Task Keep_the_previous_generation_readable_while_the_next_one_builds_Test() =>
		Keep_the_previous_generation_readable_while_the_next_one_builds();

	/// <inheritdoc />
	protected override Task<IProjectionStore<ConformanceProjection>> CreateRelocatedStoreAsync() =>
		Task.FromResult<IProjectionStore<ConformanceProjection>>(
			new PostgresProjectionStore<ConformanceProjection>(
				_fixture.ConnectionString,
				NullLogger<PostgresProjectionStore<ConformanceProjection>>.Instance,
				tenantContext: new FixedConformanceTenantContext(ConformanceTenantId),
				tableName: _tableName + "_moved",
				jsonOptions: null));

	/// <inheritdoc />
	/// <remarks>
	/// The table is created under the name the generation segment produces, WRITTEN OUT LITERALLY. The
	/// store appends the segment itself; provisioning through the same convention would follow it into a
	/// regression -- drop the generation from the store's composition and both generations would address
	/// the one table this method created, which is precisely what the side-by-side arm must see.
	/// </remarks>
	protected override async Task<IProjectionStore<ConformanceProjectionNextGeneration>>
		CreateNextGenerationStoreAsync()
	{
		await EnsureTableAsync(_tableName + "_v2").ConfigureAwait(false);

		return new PostgresProjectionStore<ConformanceProjectionNextGeneration>(
			_fixture.ConnectionString,
			NullLogger<PostgresProjectionStore<ConformanceProjectionNextGeneration>>.Instance,
			tenantContext: new FixedConformanceTenantContext(ConformanceTenantId),
			tableName: _tableName,
			jsonOptions: null);
	}

	/// <inheritdoc />
	protected override async Task<IProjectionStore<ConformanceProjection>> CreateStoreAsync()
	{
		_fixture.DockerAvailable.ShouldBeTrue(
			"a PostgreSQL container must be available -- positioned-projection conformance is never "
			+ "skipped, because an arm that passes by being skipped is indistinguishable from one that "
			+ "passed by working, and the property under test is an engine behaviour we cannot simulate.");

		await EnsureTableAsync(_tableName).ConfigureAwait(false);

		return new PostgresProjectionStore<ConformanceProjection>(
			_fixture.ConnectionString,
			NullLogger<PostgresProjectionStore<ConformanceProjection>>.Instance,
			tenantContext: new FixedConformanceTenantContext(ConformanceTenantId),
			tableName: _tableName,
			jsonOptions: null);
	}

	/// <summary>
	/// Creates the projection table in the shape the store writes, INCLUDING the position column.
	/// </summary>
	/// <remarks>
	/// <b>The default is load-bearing and both halves of it are.</b> <c>NOT NULL</c> stops a row existing
	/// in a state the conditional predicate cannot compare against; <c>-1</c> rather than <c>0</c> because
	/// zero is a legitimate stream position, so a zero default would make a brand-new row claim it had
	/// already folded the first event. Keeping a DISTINCT sentinel for each of the two no-number states is
	/// what lets a row written through the unconditional surface be told apart from one holding a complete
	/// fold; both are refused by a positioned write, and only a rebuild repairs either.
	/// </remarks>
	/// <param name="table">The table to create.</param>
	private async Task EnsureTableAsync(string table)
	{
		await using var connection = new NpgsqlConnection(_fixture.ConnectionString);
		await connection.OpenAsync().ConfigureAwait(false);

				// THE SHIPPED SCRIPT, not a local copy. Three test files each carried their own hand-written
		// CREATE TABLE and they had already drifted -- one declared tenant_id as VARCHAR(450) where its
		// siblings declared VARCHAR(255). A store whose columns changed without every copy changing
		// would still pass here and fail on a consumer's database, which is the one place no gate of
		// ours can see. Emitting it from the provider's own schema makes this arm the binding.
		_ = await connection.ExecuteAsync(
			PostgresProjectionSchema.CreateTableScript(table)).ConfigureAwait(false);
	}

	/// <summary>
	/// A fixed tenant context. The production default reads the ambient holder, which is internal, so a
	/// directly-constructed store needs one supplied.
	/// </summary>
	private sealed class FixedConformanceTenantContext(string tenantId) : ITenantContext
	{
		public string? TenantId { get; } = tenantId;

		public bool HasTenant => true;
	}
}
