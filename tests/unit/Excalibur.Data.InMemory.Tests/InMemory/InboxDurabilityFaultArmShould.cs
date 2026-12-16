// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Data.InMemory;
using Excalibur.Dispatch;
using Excalibur.Inbox.InMemory;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using Shouldly;

using Tests.Shared.Conformance.Inbox;

namespace Excalibur.Data.Tests.InMemory.Inbox;

/// <summary>
/// Non-vacuity suite for <see cref="InboxStoreConformanceTestBase.ThrowNotNoOpOnPersistenceFailure"/>
/// itself — the arm, not any one provider.
/// </summary>
/// <remarks>
/// <para>
/// WHY THIS EXISTS. That arm is inherited by eleven derivers and every one of them needs real
/// infrastructure to run, so the arm's own behaviour was provable only by waiting for a nightly run
/// against a container. It went unproven in the direction that costs most: a provider's write hung, the
/// run's <c>--blame-hang-timeout</c> fired, and the collector aborted the WHOLE test host — so one
/// provider's unterminating call silenced roughly two thousand unrelated arms rather than failing its
/// own. The arm now bounds that call and renders a verdict instead. This suite is what proves the
/// verdict works, with no container and in about two seconds.
/// </para>
/// <para>
/// <b>COVERAGE IS BY ASSERTION, NOT BY SHAPE, and that distinction is why there are eight shapes rather
/// than five.</b> The arm has four failure points. A shape that *passes* an assertion does not exercise
/// it — only a shape that reddens it proves the assertion is load-bearing. The first version of this
/// suite had five shapes that between them reddened **two** of the four, and the two it missed were both
/// persistence assertions: it proved the arm classifies termination modes correctly and proved nothing
/// about whether the arm can detect a write. A durability arm that cannot see a row is a
/// termination-mode classifier wearing the wrong name.
/// </para>
/// <list type="table">
///   <item><description><b>assertion 1</b> — the write must not report success → reddened by <c>ReturnsSuccessfully</c></description></item>
///   <item><description><b>assertion 2</b> — the HUNG verdict → reddened by <c>HangsIgnoringToken</c></description></item>
///   <item><description><b>assertion 3</b> — nothing persisted → reddened by <c>WritesThenThrows</c></description></item>
///   <item><description><b>assertion 4</b> — durably readable after repair → reddened by <c>RepairedWriteIsANoOp</c></description></item>
///   <item><description>the narrowed catch → reddened by <c>ThrowsArgumentException</c></description></item>
/// </list>
/// <para>
/// The remaining three shapes must all <em>pass</em>, and each pins a distinct reason: a terminal throw
/// is the ordinary conforming outcome; a store's own <c>TimeoutException</c> is a loud failure rather
/// than a hang; and a store that terminates ONLY because the caller's deadline fired is <b>conforming</b>,
/// because the bound the contract specifies is the caller's token. That last one carries the whole claim
/// that bounding the token is what fixes this arm, rather than merely renaming its hang.
/// </para>
/// </remarks>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Data)]
public sealed class InboxDurabilityFaultArmShould
{
	[Fact]
	public async Task PassWhenTheFaultedWriteThrowsTerminally() =>
		await RunArmAsync(FaultShape.ThrowsTerminally).ConfigureAwait(false);

	[Fact]
	public async Task PassWhenTheStoreTerminatesOnlyByObservingTheCallersDeadline() =>
		await RunArmAsync(FaultShape.HangsObservingToken).ConfigureAwait(false);

	/// <summary>
	/// A store's OWN <see cref="TimeoutException"/> is a loud terminal failure, never a hang.
	/// </summary>
	/// <remarks>
	/// This arm exists for one line of the base: the <c>when (!faulted.IsCompleted)</c> guard on the
	/// hung branch. Without it, a provider that surfaces a command timeout or a server-selection timeout
	/// — a conforming, loud failure — is caught by the hung branch and reported as having ignored its
	/// token. Delete the guard and this arm goes red; the other four stay green, because none of them
	/// throws this type. That is why it is a separate shape rather than a comment.
	/// </remarks>
	[Fact]
	public async Task PassWhenTheStoreThrowsATimeoutExceptionOfItsOwn() =>
		await RunArmAsync(FaultShape.ThrowsItsOwnTimeout).ConfigureAwait(false);

	[Fact]
	public async Task ReportHungWhenTheStoreIgnoresTheDeadlineItWasGiven()
	{
		var hung = await Should.ThrowAsync<InvalidOperationException>(
			() => RunArmAsync(FaultShape.HangsIgnoringToken)).ConfigureAwait(false);

		// The verdict has to be actionable on its own, because whoever reads it is reading a nightly log
		// and not this file: it names the deriver, both bounds, and the two causes worth checking.
		hung.Message.ShouldContain("HUNG");
		hung.Message.ShouldContain(nameof(FaultProbeDeriver));
		hung.Message.ShouldContain("did not observe");
	}

	[Fact]
	public async Task FailWhenTheFaultedWriteReturnsSuccessfullyHavingRecordedNothing()
	{
		// CaptureAsync rather than Should.ThrowAsync, and the reason is worth recording: Shouldly will
		// not let Should.ThrowAsync swallow its OWN ShouldAssertException -- which is exactly the
		// exception the arm raises here -- so the first version of this test failed by reporting the very
		// assertion it was built to observe. Measured, not assumed. Every arm that expects the base to
		// FAIL therefore goes through CaptureAsync.
		var failure = await CaptureAsync(FaultShape.ReturnsSuccessfully).ConfigureAwait(false);

		failure.ShouldNotBeNull("the arm must FAIL against a store that reports success and writes nothing");
		failure.Message.ShouldContain("never return successfully having recorded nothing");

		// Discriminates this failure from the HUNG one. Both are failures; only one of them is the
		// silent-no-op defect, and a reader who cannot tell them apart will chase the wrong cause.
		failure.Message.ShouldNotContain("HUNG");
	}

	/// <summary>
	/// The SAFETY read-back: terminating loudly is not enough if the row landed anyway.
	/// </summary>
	/// <remarks>
	/// Until this shape existed, the arm's safety assertion was exercised by nothing — every other shape
	/// either writes nothing or never terminates, so all of them PASS it, and a shape that passes an
	/// assertion does not prove the assertion is load-bearing. It is also the fixture behind the
	/// sentence the base uses to justify counting a cancellation as a pass.
	/// </remarks>
	[Fact]
	public async Task FailWhenTheFaultedWriteThrowsAfterPersistingTheRow()
	{
		var failure = await CaptureAsync(FaultShape.WritesThenThrows).ConfigureAwait(false);

		failure.ShouldNotBeNull("a write that landed and then threw must still fail this arm");
		failure.Message.ShouldContain("must not have persisted anything");
	}

	/// <summary>
	/// The LIVENESS read-back: a store that never writes anything must not pass.
	/// </summary>
	/// <remarks>
	/// The returns-success shape cannot substitute for this one — it trips the no-op assertion first, so
	/// the read-backs are never reached. This is the arm's own claim that a store which simply throws on
	/// everything cannot pass, and it had no fixture behind it either.
	/// </remarks>
	[Fact]
	public async Task FailWhenTheRepairedWriteReportsSuccessAndPersistsNothing()
	{
		var failure = await CaptureAsync(FaultShape.RepairedWriteIsANoOp).ConfigureAwait(false);

		failure.ShouldNotBeNull("a repaired write that persists nothing must fail this arm");
		failure.Message.ShouldContain("must succeed and be durably readable");
	}

	/// <summary>
	/// A malformed call is a HARNESS BUG and must not be laundered into a conforming result.
	/// </summary>
	/// <remarks>
	/// This arm exists for one clause of the base: <c>when (ex is not ArgumentException)</c>. Widen that
	/// catch back to every exception and this arm goes GREEN while the store was never reached at all —
	/// the write "threw", nothing was persisted because nothing was attempted, and the repaired write
	/// succeeded normally. Every assertion satisfied, nothing measured.
	/// </remarks>
	[Fact]
	public async Task SurfaceTheHarnessBugWhenTheFaultProducesAnArgumentException()
	{
		var failure = await CaptureAsync(FaultShape.ThrowsArgumentException).ConfigureAwait(false);

		_ = failure.ShouldBeOfType<ArgumentException>(
			"a malformed call must escape the arm as itself, not be counted as a durable failure");
	}

	private static async Task<Exception?> CaptureAsync(FaultShape shape)
	{
		try
		{
			await RunArmAsync(shape).ConfigureAwait(false);
			return null;
		}
		catch (Exception ex)
		{
			return ex;
		}
	}

	private static async Task RunArmAsync(FaultShape shape)
	{
		var deriver = new FaultProbeDeriver(shape);
		await deriver.InitializeAsync().ConfigureAwait(false);
		try
		{
			await deriver.ThrowNotNoOpOnPersistenceFailure().ConfigureAwait(false);
		}
		finally
		{
			await deriver.DisposeAsync().ConfigureAwait(false);
		}
	}

	private enum FaultShape
	{
		ThrowsTerminally,
		ThrowsItsOwnTimeout,
		HangsObservingToken,
		HangsIgnoringToken,
		ReturnsSuccessfully,
		WritesThenThrows,
		RepairedWriteIsANoOp,
		ThrowsArgumentException,
	}

	/// <summary>
	/// Drives the real base arm against a store whose faulted write has a chosen shape.
	/// </summary>
	/// <remarks>
	/// PRIVATE AND NESTED ON PURPOSE. It inherits the base's whole <c>[Fact]</c> set, and xunit collects
	/// only public classes — so as a private nested type its inherited arms are not discovered as tests
	/// of their own. The one arm under examination is invoked directly instead. A public probe deriver
	/// would silently add ~60 duplicate in-memory arms to this project's run.
	/// </remarks>
	private sealed class FaultProbeDeriver(FaultShape shape) : InboxStoreConformanceTestBase
	{
		private readonly FaultingStore _store = new(
			new InMemoryInboxStore(
				Options.Create(new InMemoryInboxOptions { MaxEntries = 10_000, RetentionPeriod = TimeSpan.FromHours(24) }),
				NullLogger<InMemoryInboxStore>.Instance,
				UntenantedContext.Instance),
			shape);

		protected override ITenantContext StoreTenantContext => UntenantedContext.Instance;

		// Small enough to keep this a ~2s unit test rather than a ~60s one.
		//
		// AND THESE ARMS ARE GENUINELY WALL-CLOCK DEPENDENT, which is worth stating because nothing
		// else will. The repository's test-timing census records no row for them -- its predicate
		// matches a short LITERAL deadline at a construction site, and here the deadline arrives as an
		// overridden contract property, which it cannot see through. That is a limit of the census, not
		// a property of these tests: a machine slow enough to take over a second inside the
		// hangs-ignoring-token arm would redden it. Read the absence of a ledger row as "the instrument
		// cannot see this", never as "there is no timing dependency here."
		protected override TimeSpan DurabilityFaultDeadline => TimeSpan.FromMilliseconds(250);

		protected override TimeSpan DurabilityFaultHangGrace => TimeSpan.FromSeconds(1);

		protected override Task<IInboxStore> CreateStoreAsync() => Task.FromResult<IInboxStore>(_store);

		/// <inheritdoc/>
		/// <remarks>
		/// A FRESH WRAPPER OVER THE SAME STATE, which is what the base asks for. Returning a brand-new
		/// <see cref="InMemoryInboxStore"/> would hand back an empty dictionary, so the post-repair
		/// read-back could never observe the write that just succeeded -- the arm would go red on a
		/// correct store, for a reason that has nothing to do with durability.
		/// </remarks>
		protected override Task<IInboxStore> CreateVerificationStoreAsync() =>
			Task.FromResult<IInboxStore>(new FaultingStore(_store.Inner, FaultShape.ThrowsTerminally));

		protected override Task InjectPersistenceFaultAsync()
		{
			_store.Faulted = true;
			return Task.CompletedTask;
		}

		protected override Task RemovePersistenceFaultAsync()
		{
			_store.Faulted = false;
			return Task.CompletedTask;
		}

		protected override Task CleanupAsync() => Task.CompletedTask;
	}

	/// <summary>
	/// Forwards every member to a real in-memory store, and intercepts only
	/// <see cref="CreateEntryAsync"/> while faulted.
	/// </summary>
	/// <remarks>
	/// Forwarding rather than stubbing is deliberate: the arm's own liveness half writes, reads back, and
	/// requires the post-repair write to be durably readable. A stub that returned defaults would pass
	/// the safety half and make the liveness half meaningless.
	/// </remarks>
	private sealed class FaultingStore(InMemoryInboxStore inner, FaultShape shape)
		: IInboxStore, IInboxStoreAdmin
	{
		internal InMemoryInboxStore Inner => inner;

		internal bool Faulted { get; set; }

		public async ValueTask<InboxEntry> CreateEntryAsync(
			string messageId, string handlerType, string messageType, byte[] payload,
			IDictionary<string, object> metadata, CancellationToken cancellationToken)
		{
			if (!Faulted)
			{
				// S7 lives HERE, not in the faulted switch: the defect it models is a REPAIRED write that
				// reports success and persists nothing, which the arm's liveness read-back must catch.
				if (shape == FaultShape.RepairedWriteIsANoOp)
				{
					return Fabricate(messageId, handlerType, messageType, payload);
				}

				return await inner.CreateEntryAsync(
					messageId, handlerType, messageType, payload, metadata, cancellationToken)
					.ConfigureAwait(false);
			}

			switch (shape)
			{
				case FaultShape.ThrowsTerminally:
					throw new InvalidOperationException("probe: the backing store rejected the write.");

				case FaultShape.ThrowsItsOwnTimeout:
					// A real provider's own timeout -- a command timeout, a server-selection timeout.
					// It is a LOUD terminal failure and must be read as conforming. The base tells it
					// apart from its own budget expiring by whether the call had completed.
					throw new TimeoutException("probe: the store's own command timeout elapsed.");

				case FaultShape.HangsObservingToken:
				{
					// Models a client that retries a transport failure and checks the caller's token
					// between attempts -- which is what the provider measured hanging in CI documents
					// itself as doing. No Task.Delay and no timer: the token IS the only thing that ends
					// this wait, which is exactly the property under examination.
					var observing = new TaskCompletionSource<InboxEntry>();
					await using var registration = cancellationToken
						.Register(() => observing.TrySetCanceled(cancellationToken)).ConfigureAwait(false);
					return await observing.Task.ConfigureAwait(false);
				}

				case FaultShape.HangsIgnoringToken:
					// The pathological store: it never completes AND never looks at its token. Only the
					// suite's own budget can end this, which is the whole reason the budget exists.
					return await new TaskCompletionSource<InboxEntry>().Task.ConfigureAwait(false);

				case FaultShape.ReturnsSuccessfully:
					// The ORIGINAL defect, modelled exactly: reports success, writes nothing. Note it does
					// NOT touch `inner`, so the base's read-back finds nothing -- the arm must still fail,
					// on the no-op assertion rather than on the read-back.
					return Fabricate(messageId, handlerType, messageType, payload);

				case FaultShape.WritesThenThrows:
					// S6: loud AND dirty. The write lands, then the call throws -- so every
					// termination-mode check is satisfied and the row is still there. This is the one
					// shape that reddens the safety read-back, and it is the fixture behind the arm's own
					// claim that terminating loudly is not sufficient.
					_ = await inner.CreateEntryAsync(
						messageId, handlerType, messageType, payload, metadata, cancellationToken)
						.ConfigureAwait(false);
					throw new InvalidOperationException("probe: the row landed, then the call failed.");

				case FaultShape.RepairedWriteIsANoOp:
					// S7's faulted half is ordinary; its defect is on the repaired path above.
					throw new InvalidOperationException("probe: the backing store rejected the write.");

				case FaultShape.ThrowsArgumentException:
					// S8: NOT a store failure at all -- a malformed call. The interface documents this for
					// a bad messageId or payload, so on the faulted path it means the FIXTURE is wrong.
					// Before the base narrowed its catch, this satisfied every assertion in the arm while
					// never reaching a store.
					throw new ArgumentException("probe: a malformed argument, i.e. a harness bug.");

				default:
					// Not ArgumentOutOfRangeException: `shape` is this type's own construction state, not
					// a parameter of this method, so naming it as a paramName is a lie the analyzer
					// correctly refuses (CA2208). An unhandled shape is an invalid state of the probe.
					throw new InvalidOperationException($"unhandled probe shape: {shape}");
			}
		}

		/// <summary>
		/// An entry that looks like a successful write and corresponds to nothing on disk.
		/// </summary>
		private static InboxEntry Fabricate(string messageId, string handlerType, string messageType, byte[] payload) =>
			new()
			{
				MessageId = messageId,
				HandlerType = handlerType,
				MessageType = messageType,
				Payload = payload,
			};

		public ValueTask MarkProcessedAsync(string messageId, string handlerType, CancellationToken cancellationToken) =>
			inner.MarkProcessedAsync(messageId, handlerType, cancellationToken);

		public ValueTask<bool> TryMarkAsProcessedAsync(string messageId, string handlerType, CancellationToken cancellationToken) =>
			inner.TryMarkAsProcessedAsync(messageId, handlerType, cancellationToken);

		public ValueTask<bool> IsProcessedAsync(string messageId, string handlerType, CancellationToken cancellationToken) =>
			inner.IsProcessedAsync(messageId, handlerType, cancellationToken);

		public ValueTask<InboxEntry?> GetEntryAsync(string messageId, string handlerType, CancellationToken cancellationToken) =>
			inner.GetEntryAsync(messageId, handlerType, cancellationToken);

		public ValueTask<InboxMarkFailedOutcome> MarkFailedAsync(
			string messageId, string handlerType, string errorMessage, CancellationToken cancellationToken) =>
			inner.MarkFailedAsync(messageId, handlerType, errorMessage, cancellationToken);

		public ValueTask<InboxMarkFailedOutcome> MarkFailedAsync(
			KeyedTenantPartition tenant, string messageId, string handlerType, string errorMessage,
			int retryCount, CancellationToken cancellationToken) =>
			((IInboxStoreAdmin)inner).MarkFailedAsync(
				tenant, messageId, handlerType, errorMessage, retryCount, cancellationToken);

		public ValueTask<IEnumerable<InboxEntry>> GetAllTenantsFailedEntriesAsync(
			int maxRetries, DateTimeOffset? olderThan, int batchSize, CancellationToken cancellationToken) =>
			((IInboxStoreAdmin)inner).GetAllTenantsFailedEntriesAsync(
				maxRetries, olderThan, batchSize, cancellationToken);

		public ValueTask<IEnumerable<InboxEntry>> GetAllTenantsEntriesAsync(CancellationToken cancellationToken) =>
			((IInboxStoreAdmin)inner).GetAllTenantsEntriesAsync(cancellationToken);

		public ValueTask<IEnumerable<InboxEntry>> GetAllTenantsRecoveryEntriesAsync(
			DateTimeOffset? olderThan, int batchSize, CancellationToken cancellationToken) =>
			((IInboxStoreAdmin)inner).GetAllTenantsRecoveryEntriesAsync(olderThan, batchSize, cancellationToken);

		public ValueTask<bool> RecordRecoveryDispositionAsync(KeyedTenantPartition tenant, string messageId, string handlerType,
			int expectedRetryCount, InboxRecoveryDisposition disposition, bool recordFailure, string errorMessage, CancellationToken cancellationToken) =>
			((IInboxStoreAdmin)inner).RecordRecoveryDispositionAsync(tenant, messageId, handlerType,
				expectedRetryCount, disposition, recordFailure, errorMessage, cancellationToken);

		public ValueTask<InboxStatistics> GetAllTenantsStatisticsAsync(CancellationToken cancellationToken) =>
			((IInboxStoreAdmin)inner).GetAllTenantsStatisticsAsync(cancellationToken);

		public ValueTask<int> CleanupAllTenantsProcessedEntriesAsync(
			DateTimeOffset olderThan, CancellationToken cancellationToken) =>
			((IInboxStoreAdmin)inner).CleanupAllTenantsProcessedEntriesAsync(olderThan, cancellationToken);
	}
}
