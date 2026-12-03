// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Data;
using Excalibur.Data.CloudNative;
using Excalibur.Dispatch;
using Excalibur.EventSourcing;

using Tests.Shared.Conformance.EventStore;

namespace Excalibur.Integration.Tests.Data.EventStore;

/// <summary>
/// The <see cref="IEventStoreStreamReader"/> contract, run against a real document store.
/// </summary>
/// <remarks>
/// Every safety arm has a liveness partner: the reader refuses the foreign tenant AND serves its own; it
/// refuses a page with a hole AND returns the contiguous one.
/// </remarks>
public abstract class EventStoreStreamReaderShouldBase
{
	protected const string AggregateType = "StreamReaderAggregate";
	protected const string AggregateId = "reader-1";
	protected const string Tenant = "alpha";

	/// <summary>Creates a store over the suite's per-test container or collection.</summary>
	protected abstract IEventStore CreateStore(
		ITenantContext tenantContext,
		Func<IReadOnlyList<CloudStoredEvent>, IReadOnlyList<CloudStoredEvent>>? pageInterceptor = null);

	protected static KeyedTenantPartition Alpha => KeyedTenantPartition.Scoped(Tenant);

	protected static IEventStoreStreamReader Reader(IEventStore store) =>
		store.GetService(typeof(IEventStoreStreamReader)).ShouldBeAssignableTo<IEventStoreStreamReader>()!;

	protected async Task SeedAsync(int count)
	{
		var writer = CreateStore(new FixedTestTenantContext(Tenant));
		try
		{
			var events = Enumerable.Range(0, count)
				.Select(i => new TestDomainEvent { AggregateId = AggregateId, EventId = $"e{i}", Data = $"d{i}" })
				.ToList();
			(await writer.AppendAsync(AggregateId, AggregateType, events, -1, CancellationToken.None))
				.Success.ShouldBeTrue();
		}
		finally
		{
			await ((IAsyncDisposable)writer).DisposeAsync();
		}
	}

	[Fact]
	public async Task ReturnMinusOneAndAnEmptyPageForAnEmptyStream()
	{
		var reader = Reader(CreateStore(new FixedTestTenantContext(Tenant)));

		(await reader.GetHeadAsync(Alpha, AggregateId, AggregateType, CancellationToken.None)).ShouldBe(-1);
		(await reader.LoadPageAsync(Alpha, AggregateId, AggregateType, -1, 10, CancellationToken.None)).ShouldBeEmpty();
	}

	[Fact]
	public async Task ReadTheHeadAndContiguousBoundedPagesOfACommittedStream()
	{
		await SeedAsync(5);
		var reader = Reader(CreateStore(new FixedTestTenantContext(Tenant)));

		(await reader.GetHeadAsync(Alpha, AggregateId, AggregateType, CancellationToken.None)).ShouldBe(4);

		var first = await reader.LoadPageAsync(Alpha, AggregateId, AggregateType, -1, 2, CancellationToken.None);
		first.Select(e => e.Version).ShouldBe([0L, 1L]);
		first.Select(e => e.EventId).ShouldBe(["e0", "e1"]);
		first.ShouldAllBe(e => e.TenantId == Tenant && e.AggregateId == AggregateId && e.AggregateType == AggregateType);

		(await reader.LoadPageAsync(Alpha, AggregateId, AggregateType, 1, 10, CancellationToken.None))
			.Select(e => e.Version).ShouldBe([2L, 3L, 4L]);
		(await reader.LoadPageAsync(Alpha, AggregateId, AggregateType, 4, 10, CancellationToken.None)).ShouldBeEmpty();
		(await reader.LoadPageAsync(Alpha, AggregateId, AggregateType, long.MaxValue, 1, CancellationToken.None)).ShouldBeEmpty();
	}

	[Fact]
	public async Task RefuseATenantOutsideTheStoreScope()
	{
		await SeedAsync(1);
		var reader = Reader(CreateStore(new FixedTestTenantContext(Tenant)));
		var beta = KeyedTenantPartition.Scoped("beta");

		await Should.ThrowAsync<UnauthorizedAccessException>(
			async () => await reader.GetHeadAsync(beta, AggregateId, AggregateType, CancellationToken.None));
		await Should.ThrowAsync<UnauthorizedAccessException>(
			async () => await reader.LoadPageAsync(beta, AggregateId, AggregateType, -1, 10, CancellationToken.None));
	}

	/// <summary>
	/// The context answers the authorized tenant on its first read, which is the one that authorizes, and a
	/// different tenant on every later read. A reader that composes its key from a second ambient read
	/// addresses the other tenant's (empty) stream; a reader that binds the authorized parameter is unaffected.
	/// A fresh store per call, because each call authorizes once.
	/// </summary>
	[Fact]
	public async Task BindTheAuthorizedTenantAgainstALaterAmbientChange()
	{
		await SeedAsync(3);

		(await Reader(CreateStore(new ChangesAfterFirstReadTenantContext(Tenant, "beta")))
			.GetHeadAsync(Alpha, AggregateId, AggregateType, CancellationToken.None)).ShouldBe(2);
		(await Reader(CreateStore(new ChangesAfterFirstReadTenantContext(Tenant, "beta")))
			.LoadPageAsync(Alpha, AggregateId, AggregateType, -1, 10, CancellationToken.None))
			.Select(e => e.Version).ShouldBe([0L, 1L, 2L]);
	}

	[Fact]
	public async Task RefuseAPageWithAMissingVersion()
	{
		await SeedAsync(3);
		var reader = Reader(CreateStore(new FixedTestTenantContext(Tenant),
			rows => [rows[0], rows[2]]));

		await Should.ThrowAsync<InvalidOperationException>(
			async () => await reader.LoadPageAsync(Alpha, AggregateId, AggregateType, -1, 10, CancellationToken.None));
	}

	[Fact]
	public async Task RefuseAPageOutOfVersionOrder()
	{
		await SeedAsync(3);
		var reader = Reader(CreateStore(new FixedTestTenantContext(Tenant),
			rows => [rows[1], rows[0], rows[2]]));

		await Should.ThrowAsync<InvalidOperationException>(
			async () => await reader.LoadPageAsync(Alpha, AggregateId, AggregateType, -1, 10, CancellationToken.None));
	}

	[Fact]
	public async Task RefuseAPageCarryingAForeignStreamRow()
	{
		await SeedAsync(2);
		var reader = Reader(CreateStore(new FixedTestTenantContext(Tenant),
			rows => [rows[0], rows[1] with { PartitionKeyValue = TenantScopedKey.Compose("beta", AggregateType, AggregateId) }]));

		await Should.ThrowAsync<InvalidOperationException>(
			async () => await reader.LoadPageAsync(Alpha, AggregateId, AggregateType, -1, 10, CancellationToken.None));
	}

	[Fact]
	public async Task RefuseAPageCarryingAnotherAggregatesRow()
	{
		await SeedAsync(2);
		var reader = Reader(CreateStore(new FixedTestTenantContext(Tenant),
			rows => [rows[0], rows[1] with { AggregateType = "Other" }]));

		await Should.ThrowAsync<InvalidOperationException>(
			async () => await reader.LoadPageAsync(Alpha, AggregateId, AggregateType, -1, 10, CancellationToken.None));
	}

	[Fact]
	public async Task ObserveAnAppendMadeThroughAnotherStoreInstanceImmediately()
	{
		var reader = Reader(CreateStore(new FixedTestTenantContext(Tenant)));
		(await reader.GetHeadAsync(Alpha, AggregateId, AggregateType, CancellationToken.None)).ShouldBe(-1);

		await SeedAsync(2);

		(await reader.GetHeadAsync(Alpha, AggregateId, AggregateType, CancellationToken.None)).ShouldBe(1);
		(await reader.LoadPageAsync(Alpha, AggregateId, AggregateType, -1, 10, CancellationToken.None))
			.Select(e => e.EventId).ShouldBe(["e0", "e1"]);
	}

	private sealed class ChangesAfterFirstReadTenantContext(string first, string later) : ITenantContext
	{
		private int _reads;

		public string? TenantId => Interlocked.Increment(ref _reads) == 1 ? first : later;

		public bool HasTenant => true;
	}
}
