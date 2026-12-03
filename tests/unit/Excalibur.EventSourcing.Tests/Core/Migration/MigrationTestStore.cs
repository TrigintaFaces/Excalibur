// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.EventSourcing.InMemory;
using Excalibur.EventSourcing.Migration;

using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.EventSourcing.Tests.Core.Migration;

/// <summary>
/// Shared arrangement for the migration arms: a real in-memory event store, a seeded source stream, and a
/// thin pass-through wrapper for the three things the in-memory store cannot produce on demand (a refused
/// or unconfirmed append, a crash, and an event whose payload is gone).
/// </summary>
internal static class MigrationTestStore
{
	public const string AggregateType = "Order";

	public static InMemoryEventStore Create() => new(UntenantedContext.Instance);

	public static EventBatchMigrator Migrator(IEventStore store) =>
		new(store, NullLogger<EventBatchMigrator>.Instance);

	/// <summary>Appends <paramref name="count"/> events, each with a distinct payload and metadata.</summary>
	public static async Task SeedAsync(IEventStore store, string aggregateId, int count, string aggregateType = AggregateType)
	{
		var events = Enumerable.Range(0, count).Select(i => new EventData(
			$"{aggregateId}-evt-{i}",
			"Test.Happened",
			new DateTimeOffset(2026, 1, 1, 0, 0, i, TimeSpan.Zero),
			new byte[] { 1, 2, (byte)i },
			new byte[] { 9, (byte)i }));
		var result = await store.AppendAsync(aggregateId, aggregateType, events, -1, CancellationToken.None);
		result.Success.ShouldBeTrue();
	}

	public static async Task<IReadOnlyList<StoredEvent>> LoadAsync(
		IEventStore store, string aggregateId, string aggregateType = AggregateType) =>
		await store.LoadAsync(aggregateId, aggregateType, CancellationToken.None);

	/// <summary>
	/// Asserts the target is exactly the source copied: same order, same type, payload and metadata bytes,
	/// contiguous versions from zero, and the derived identifier for each event.
	/// </summary>
	public static async Task ShouldBeTheMigratedCopyAsync(
		IEventStore store, string sourceId, string targetId, int expectedCount)
	{
		var source = await LoadAsync(store, sourceId);
		var target = await LoadAsync(store, targetId);
		target.Count.ShouldBe(expectedCount);
		for (var i = 0; i < expectedCount; i++)
		{
			target[i].Version.ShouldBe(i);
			target[i].EventType.ShouldBe(source[i].EventType);
			target[i].EventData.ShouldBe(source[i].EventData);
			target[i].Metadata.ShouldBe(source[i].Metadata);
			target[i].Timestamp.ShouldBe(source[i].Timestamp);
			target[i].EventId.ShouldBe(EventBatchMigrator.DeriveTargetEventId(
				AggregateType, sourceId, source[i].Version, source[i].EventId, AggregateType, targetId));
		}
	}
}

/// <summary>
/// Passes every call to the wrapped store, except where a hook says otherwise.
/// </summary>
internal sealed class InterceptingEventStore(IEventStore inner) : IEventStore
{
	/// <summary>Gets the number of appends attempted through this wrapper.</summary>
	public int AppendCalls { get; private set; }

	/// <summary>
	/// Gets or sets a hook given the 1-based append number and a delegate that performs the real append.
	/// Whatever it returns is the append's result; it may also throw.
	/// </summary>
	public Func<int, Func<ValueTask<AppendResult>>, ValueTask<AppendResult>>? OnAppend { get; set; }

	/// <summary>Gets or sets a hook that rewrites what a load returns.</summary>
	public Func<IReadOnlyList<StoredEvent>, IReadOnlyList<StoredEvent>>? OnLoad { get; set; }

	public async ValueTask<IReadOnlyList<StoredEvent>> LoadAsync(
		string aggregateId, string aggregateType, CancellationToken cancellationToken)
	{
		var events = await inner.LoadAsync(aggregateId, aggregateType, cancellationToken);
		return OnLoad is null ? events : OnLoad(events);
	}

	public async ValueTask<IReadOnlyList<StoredEvent>> LoadAsync(
		string aggregateId, string aggregateType, long fromVersion, CancellationToken cancellationToken)
	{
		var events = await inner.LoadAsync(aggregateId, aggregateType, fromVersion, cancellationToken);
		return OnLoad is null ? events : OnLoad(events);
	}

	public ValueTask<AppendResult> AppendAsync(
		string aggregateId, string aggregateType, IEnumerable<EventData> events, long expectedVersion,
		CancellationToken cancellationToken)
	{
		AppendCalls++;
		ValueTask<AppendResult> Real() =>
			inner.AppendAsync(aggregateId, aggregateType, events, expectedVersion, cancellationToken);
		return OnAppend is null ? Real() : OnAppend(AppendCalls, Real);
	}
}
