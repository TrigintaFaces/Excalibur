// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Data.CosmosDb;
using Excalibur.EventSourcing.Subscriptions;

namespace Excalibur.Data.CosmosDb.Tests.ChangeFeed;

/// <summary>
/// The one copy of the bookkeeping every Cosmos DB change-feed subscription uses to advance its
/// checkpoint: refuse to continue when another reader moved it, and do not mistake this instance's own
/// write, whose response was lost, for another reader's.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "ChangeFeed")]
public sealed class ChangeFeedCheckpointCursorShould
{
	private const string Key = "reader";
	private static readonly CancellationToken None = CancellationToken.None;

	private readonly FaultingStore _store = new();
	private readonly ChangeFeedCheckpointCursor _sut;

	public ChangeFeedCheckpointCursorShould() => _sut = new ChangeFeedCheckpointCursor(_store, Key);

	[Fact]
	public async Task AdvanceFromTheTokenItLoadedAndThenFromTheTokenItWrote()
	{
		(await _sut.LoadAsync(None)).ShouldBeNull();

		(await _sut.AdvanceAsync("a", None)).ShouldBe(CheckpointAdvanceOutcome.Advanced);
		(await _sut.AdvanceAsync("b", None)).ShouldBe(CheckpointAdvanceOutcome.Advanced);

		(await _store.LoadAsync(Key, None)).ShouldBe("b");
	}

	[Fact]
	public async Task ReportSupersededAndWriteNothing_WhenAnotherReaderMovedTheCheckpoint()
	{
		_ = await _sut.LoadAsync(None);
		_ = await _store.AdvanceAsync(Key, null, "other", None);

		(await _sut.AdvanceAsync("a", None)).ShouldBe(CheckpointAdvanceOutcome.Superseded);

		(await _store.LoadAsync(Key, None)).ShouldBe("other");
	}

	[Fact]
	public async Task ReportSuperseded_WhenAnotherReaderWroteAnIdenticalTokenAndNothingOfItsOwnIsUnsettled()
	{
		// Two readers in step would otherwise adopt each other's writes forever and never be told apart.
		_ = await _sut.LoadAsync(None);
		_ = await _store.AdvanceAsync(Key, null, "a", None);

		(await _sut.AdvanceAsync("a", None)).ShouldBe(CheckpointAdvanceOutcome.Superseded);
	}

	[Fact]
	public async Task Continue_AfterAnAdvanceThatThrewButWasApplied()
	{
		_ = await _sut.LoadAsync(None);
		_store.Fault = Fault.AfterWrite;
		_ = await Should.ThrowAsync<IOException>(() => _sut.AdvanceAsync("a", None));

		// The store holds "a", this instance's own write. It must not be taken for another reader's.
		(await _sut.AdvanceAsync("b", None)).ShouldBe(CheckpointAdvanceOutcome.Advanced);

		(await _store.LoadAsync(Key, None)).ShouldBe("b");
	}

	[Fact]
	public async Task Continue_AfterAnAdvanceThatThrewAndWasNotApplied()
	{
		_ = await _sut.LoadAsync(None);
		_store.Fault = Fault.BeforeWrite;
		_ = await Should.ThrowAsync<IOException>(() => _sut.AdvanceAsync("a", None));

		(await _sut.AdvanceAsync("b", None)).ShouldBe(CheckpointAdvanceOutcome.Advanced);

		(await _store.LoadAsync(Key, None)).ShouldBe("b");
	}

	[Fact]
	public async Task Continue_AfterTwoThrownAdvancesOfWhichOnlyTheSecondWasApplied()
	{
		_ = await _sut.LoadAsync(None);
		_store.Fault = Fault.BeforeWrite;
		_ = await Should.ThrowAsync<IOException>(() => _sut.AdvanceAsync("a", None));
		_store.Fault = Fault.AfterWrite;
		_ = await Should.ThrowAsync<IOException>(() => _sut.AdvanceAsync("b", None));

		(await _sut.AdvanceAsync("c", None)).ShouldBe(CheckpointAdvanceOutcome.Advanced);

		(await _store.LoadAsync(Key, None)).ShouldBe("c");
	}

	[Fact]
	public async Task ReportSupersededAndWriteNothing_WhenAnotherReaderMovedPastItsUnsettledWrite()
	{
		_ = await _sut.LoadAsync(None);
		_store.Fault = Fault.AfterWrite;
		_ = await Should.ThrowAsync<IOException>(() => _sut.AdvanceAsync("a", None));
		_ = await _store.AdvanceAsync(Key, "a", "other", None);

		(await _sut.AdvanceAsync("b", None)).ShouldBe(CheckpointAdvanceOutcome.Superseded);

		(await _store.LoadAsync(Key, None)).ShouldBe("other");
	}

	[Fact]
	public void DescribeTheStopAndCarryTheCheckpointKey()
	{
		var exception = _sut.CreateSupersededException("subscription-1");

		exception.CheckpointKey.ShouldBe(Key);
		exception.Message.ShouldContain("subscription-1");
		exception.Message.ShouldContain("idempotent");
		_ = exception.ShouldBeAssignableTo<InvalidOperationException>();
	}

	private enum Fault
	{
		None,
		BeforeWrite,
		AfterWrite,
	}

	/// <summary>The in-memory store, able to lose one advance's response before or after applying it.</summary>
	private sealed class FaultingStore : IChangeFeedCheckpointStore
	{
		private readonly InMemoryChangeFeedCheckpointStore _inner = new();

		public Fault Fault { get; set; }

		public Task<string?> LoadAsync(string subscriptionId, CancellationToken cancellationToken) =>
			_inner.LoadAsync(subscriptionId, cancellationToken);

		public async Task<CheckpointAdvanceOutcome> AdvanceAsync(
			string subscriptionId,
			string? expectedContinuationToken,
			string newContinuationToken,
			CancellationToken cancellationToken)
		{
			var fault = Fault;
			Fault = Fault.None;

			if (fault == Fault.BeforeWrite)
			{
				throw new IOException("Injected: the request never reached the store.");
			}

			var outcome = await _inner.AdvanceAsync(
				subscriptionId, expectedContinuationToken, newContinuationToken, cancellationToken);

			return fault == Fault.AfterWrite
				? throw new IOException("Injected: the response was lost after the store applied the write.")
				: outcome;
		}
	}
}
