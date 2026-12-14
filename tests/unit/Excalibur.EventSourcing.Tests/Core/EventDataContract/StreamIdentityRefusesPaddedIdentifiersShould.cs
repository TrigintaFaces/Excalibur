// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.EventSourcing.InMemory;
using Excalibur.EventSourcing.Migration;

using Microsoft.Extensions.Logging.Abstractions;

using Shouldly;

using Xunit;

namespace Excalibur.EventSourcing.Tests.Core.EventDataContract;

/// <summary>
/// An identifier that forms part of a stream's key may not carry leading or trailing whitespace.
/// </summary>
/// <remarks>
/// <para>
/// WHY THIS IS A REFUSAL AND NOT A TRIM. SQL Server's <c>=</c> pads the shorter operand with blanks, and a
/// binary collation does not change it — measured against a real SQL Server in
/// <c>SqlServerTenantPaddingSemanticsShould</c>. The shipped SQL Server event-store schema therefore puts a
/// persisted byte length beside each key column (<c>AggregateIdLength</c>, <c>AggregateTypeLength</c>,
/// <c>EventIdLength</c>) so that <c>order-1</c> and <c>order-1 </c> remain two streams rather than one.
/// That makes a padded identifier a DISTINCT stream, which is the dangerous half: a caller who appends under
/// <c>order-1 </c> and reads under <c>order-1</c> gets an empty stream and no error. Trimming instead would
/// silently merge two callers' streams, so the value is refused at the boundary and the caller is told.
/// </para>
/// <para>
/// <c>TenantId</c> has had this guard at 22 entry points; the three identifiers below had none, which is the
/// asymmetry these arms close. Each arm is paired with a liveness twin: a guard that refused everything
/// would satisfy the safety half alone.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
public sealed class StreamIdentityRefusesPaddedIdentifiersShould
{
	[Theory]
	[InlineData(" order-1")]
	[InlineData("order-1 ")]
	[InlineData("\torder-1")]
	[InlineData("order-1\n")]
	public void RefuseAnIdentifierCarryingSurroundingWhitespace(string padded)
	{
		StreamIdentity.HasSurroundingWhitespace(padded).ShouldBeTrue();

		var thrown = Should.Throw<ArgumentException>(
			() => StreamIdentity.ThrowIfSurroundingWhitespace(padded, "aggregateId"));

		thrown.ParamName.ShouldBe("aggregateId");
		// The message must say WHY it is not trimmed, or the next reader trims it.
		thrown.Message.ShouldContain("refused");
	}

	// LIVENESS. A guard that refused every identifier would pass the arm above and break every host.
	[Theory]
	[InlineData("order-1")]
	[InlineData("order 1")]            // interior whitespace is NOT inspected
	[InlineData("a")]
	[InlineData("ORDER-1/segment")]
	public void AdmitAnIdentifierWithNoSurroundingWhitespace(string clean)
	{
		StreamIdentity.HasSurroundingWhitespace(clean).ShouldBeFalse();

		Should.NotThrow(() => StreamIdentity.ThrowIfSurroundingWhitespace(clean, "aggregateId"));
	}

	// A value that names nothing at all is a separate decision each entry point makes for itself, exactly
	// as TenantId does. Reporting it here would make every caller's missing-value rule this type's problem.
	[Theory]
	[InlineData(null)]
	[InlineData("")]
	[InlineData("   ")]
	[InlineData("\t")]
	public void LeaveAValueThatNamesNothingToItsCallersOwnRule(string? nothing)
	{
		StreamIdentity.HasSurroundingWhitespace(nothing).ShouldBeFalse();

		Should.NotThrow(() => StreamIdentity.ThrowIfSurroundingWhitespace(nothing, "aggregateId"));
	}

	[Fact]
	public void RefuseAPaddedEventIdWhenEventDataIsConstructed()
	{
		var thrown = Should.Throw<ArgumentException>(
			() => new EventData("evt-1 ", "OrderPlaced", DateTimeOffset.UtcNow,
				ReadOnlyMemory<byte>.Empty, metadata: null));

		thrown.ParamName.ShouldBe("eventId");
	}

	// LIVENESS for the EventData arm: construction must still work for a well-formed event id.
	[Fact]
	public void ConstructEventDataForAnUnpaddedEventId()
	{
		var data = new EventData("evt-1", "OrderPlaced", DateTimeOffset.UtcNow,
			ReadOnlyMemory<byte>.Empty, metadata: null);

		data.EventId.ShouldBe("evt-1");
	}

	[Fact]
	public void RefuseAPaddedEventTypeWhenEventDataIsConstructed()
	{
		var thrown = Should.Throw<ArgumentException>(
			() => new EventData("evt-1", " OrderPlaced", DateTimeOffset.UtcNow,
				ReadOnlyMemory<byte>.Empty, metadata: null));

		thrown.ParamName.ShouldBe("eventType");
	}

	/// <summary>
	/// A stream migration refuses a padded TARGET key, because the target is the key it is minting.
	/// </summary>
	/// <remarks>
	/// This is the costliest instance of the class and the reason the guard is not only on the
	/// repository. The target key is consumer-authored, and the migrator reads the target's checkpoint
	/// and appends to it using the same padded value — so the two agree, the operation reports
	/// <c>Completed</c>, and the migrated history lands on a key nothing will ever look for. Silent, on a
	/// path a consumer drives, in the one operation whose whole purpose is choosing a new key.
	/// </remarks>
	[Theory]
	[InlineData("target ")]
	[InlineData(" target")]
	public async Task RefuseAPaddedMigrationTargetKey(string paddedTarget)
	{
		var store = new InMemoryEventStore(UntenantedContext.Instance);
		var migrator = new EventBatchMigrator(store, NullLogger<EventBatchMigrator>.Instance);

		var thrown = await Should.ThrowAsync<ArgumentException>(
			() => migrator.MigrateAsync(
				new MigrationPlan("Order", "source", paddedTarget),
				new MigrationOptions { BatchSize = 10 },
				CancellationToken.None));

		thrown.Message.ShouldContain("refused");
	}

	// THE SOURCE IS NOT GUARDED, deliberately: a padded key already in the consumer's store is exactly
	// the history this operation exists to move. Refusing it would make that history unmovable, which is
	// the opposite of the point. This arm fails if someone "completes" the guard by adding the source.
	[Fact]
	public async Task MigrateAwayFromAPaddedSourceKey()
	{
		var store = new InMemoryEventStore(UntenantedContext.Instance);
		var appended = await store.AppendAsync(
			"legacy ", "Order", new IDomainEvent[] { new PaddedSourceEvent { EventId = Guid.NewGuid().ToString() } },
			-1, CancellationToken.None);
		appended.Success.ShouldBeTrue();

		var migrator = new EventBatchMigrator(store, NullLogger<EventBatchMigrator>.Instance);

		var result = await migrator.MigrateAsync(
			new MigrationPlan("Order", "legacy ", "legacy"),
			new MigrationOptions { BatchSize = 10 },
			CancellationToken.None);

		result.Outcome.ShouldBe(MigrationPlanOutcome.Completed);
		result.EventsAppended.ShouldBe(1);
	}

	[Theory]
	// A NEW category is held to the full addressability rule, not only to the padding rule. Every one of
	// these is refused by the stream-name attribute and by the repository's own category check, and every
	// one was accepted here -- which made a migration the single public surface able to write a category
	// nothing else in the framework would accept.
	[InlineData("orders/2024")]
	[InlineData("-leading")]
	[InlineData("trailing-")]
	[InlineData("two words")]
	[InlineData("brace{name}")]
	public async Task RefuseAMigrationTargetCategoryThatCannotAddressAStream(string badCategory)
	{
		var store = new InMemoryEventStore(UntenantedContext.Instance);
		var migrator = new EventBatchMigrator(store, NullLogger<EventBatchMigrator>.Instance);

		_ = await Should.ThrowAsync<ArgumentException>(
			() => migrator.MigrateAsync(
				new MigrationPlan("Order", "source", "target", badCategory),
				new MigrationOptions { BatchSize = 10 },
				CancellationToken.None));
	}

	// LIVENESS, AND IT IS THE ARM THAT MATTERS MOST HERE. This operation is what a consumer would use to
	// REPAIR events already sitting under a category the framework now refuses -- so validating the target
	// must not refuse the migration that performs the repair. The target category is only checked when the
	// plan actually SUPPLIES one: it otherwise falls back to the source, and a category already in the
	// consumer's store is not ours to invalidate. Guarding the fallback would have blocked the repair
	// rather than enabled it, which is the defect this arm exists to catch.
	[Fact]
	public async Task MigrateEventsOutOfACategoryTheFrameworkWouldNowRefuse()
	{
		var store = new InMemoryEventStore(UntenantedContext.Instance);
		var appended = await store.AppendAsync(
			"o-1", "orders/2024", new IDomainEvent[] { new PaddedSourceEvent { EventId = Guid.NewGuid().ToString() } },
			-1, CancellationToken.None);
		appended.Success.ShouldBeTrue();

		var migrator = new EventBatchMigrator(store, NullLogger<EventBatchMigrator>.Instance);

		// No target category supplied, so the events keep their category and only the key moves. The
		// source category is never validated, which is what makes the repair possible at all.
		var result = await migrator.MigrateAsync(
			new MigrationPlan("orders/2024", "o-1", "o-2"),
			new MigrationOptions { BatchSize = 10 },
			CancellationToken.None);

		result.Outcome.ShouldBe(MigrationPlanOutcome.Completed);
		result.EventsAppended.ShouldBe(1);
	}

	[Fact]
	public async Task MigrateIntoAValidCategoryFromOneTheFrameworkWouldNowRefuse()
	{
		// The full repair: events under a refused category move to a category the framework accepts. Both
		// halves of the asymmetry are exercised in one operation -- the source is admitted because it is
		// only read, and the target is validated because it becomes a permanent address.
		var store = new InMemoryEventStore(UntenantedContext.Instance);
		var appended = await store.AppendAsync(
			"o-1", "orders/2024", new IDomainEvent[] { new PaddedSourceEvent { EventId = Guid.NewGuid().ToString() } },
			-1, CancellationToken.None);
		appended.Success.ShouldBeTrue();

		var migrator = new EventBatchMigrator(store, NullLogger<EventBatchMigrator>.Instance);

		var result = await migrator.MigrateAsync(
			new MigrationPlan("orders/2024", "o-1", "o-1", "orders.2024"),
			new MigrationOptions { BatchSize = 10 },
			CancellationToken.None);

		result.Outcome.ShouldBe(MigrationPlanOutcome.Completed);
		result.EventsAppended.ShouldBe(1);
		(await store.LoadAsync("o-1", "orders.2024", CancellationToken.None)).Count.ShouldBe(1);
	}

	[MessageName("Test.StreamIdentity.PaddedSourceEvent")]
	private sealed record PaddedSourceEvent : DomainEvent
	{
	}
}
