// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics;

using Excalibur.Dispatch;
using Excalibur.Dispatch.ErrorHandling;
using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.Middleware.Inbox;
using Excalibur.Dispatch.Options.Configuration;
using Excalibur.Dispatch.Options.Resilience;
using Excalibur.Dispatch.Resilience;
using Excalibur.Dispatch.Serialization;
using Excalibur.Outbox;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

using Shouldly;

using DrainOptions = Excalibur.Dispatch.Options.Delivery.InboxOptions;
using ValidationException = Excalibur.Dispatch.Exceptions.ValidationException;

namespace Excalibur.Integration.Tests.Data.Inbox;

/// <summary>
/// The admission path the inbox middleware takes for a store. A plain relational store takes
/// <see cref="Scoped"/>; the other two are reached by stores that declare only that protocol, and are
/// forced here on a real relational store by hiding its other capabilities.
/// </summary>
public enum InboxAdmissionPath
{
	/// <summary>The store's own native transaction (what SQL Server and Postgres take in production).</summary>
	Scoped,

	/// <summary>The self-expiring lease (<see cref="ILeasedInboxStore"/>).</summary>
	Lease,

	/// <summary>The first-writer-wins claim (<see cref="IClaimableInboxStore"/>).</summary>
	Claim,
}

/// <summary>
/// Raw access to one inbox row on the real database, bypassing the store, so an arm reads what was
/// actually persisted and can expire a lease without waiting for the database clock.
/// </summary>
public interface IInboxRowProbe
{
	/// <summary>Reads the row for a message id, or <see langword="null"/> when none exists.</summary>
	Task<InboxRawRow?> ReadAsync(string messageId);

	/// <summary>Moves a live lease on the row into the past, as the database clock eventually would.</summary>
	Task ExpireLeaseAsync(string messageId);

	/// <summary>Moves the row's last and next attempt times into the past, so the next drain selects it.</summary>
	Task MakeDueForRetryAsync(string messageId);
}

/// <summary>One inbox row as stored.</summary>
public sealed record InboxRawRow(int Status, string MessageType, int PayloadLength, int RetryCount, bool HasLease);

/// <summary>
/// Drives the shipped <see cref="InboxMiddleware"/> over a real store when the caller's cancellation
/// token is cancelled at the instant the handler returns, and when a stage after the inbox refuses the
/// message before any handler runs.
/// </summary>
/// <remarks>
/// <para>
/// The caller's token is cancelled by the handler itself, immediately before it returns, so the
/// cancellation lands after the effect and before the inbox records the outcome. No sleep orders anything.
/// A lease is expired by moving its column into the past on the real row rather than by waiting.
/// </para>
/// <para>
/// A refusal is delivered the way the shipped authorization and validation stages deliver one to the
/// inbox: as the <see cref="UnauthorizedAccessException"/> or <see cref="ValidationException"/> those stages
/// throw. The inbox sees only the exception, so the arm does not need the stages themselves.
/// </para>
/// </remarks>
internal static class InboxFinalizationUnderCallerCancellation
{
	internal static readonly TimeSpan FinalizationBound = TimeSpan.FromSeconds(2);
	private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(60);

	internal static InboxMiddleware CreateMiddleware(IInboxStore store) =>
		new(
			Microsoft.Extensions.Options.Options.Create(
				new InboxConfigurationOptions { Enabled = true, ProcessingTimeout = FinalizationBound }),
			store,
			deduplicator: null,
			NullLogger<InboxMiddleware>.Instance,
			Excalibur.Dispatch.UntenantedContext.Instance,
			Microsoft.Extensions.Options.Options.Create(new Excalibur.Dispatch.TenantContextOptions()));

	internal static IInboxStore OnPath(IInboxStore store, InboxAdmissionPath path, bool hangFinalization = false) =>
		path == InboxAdmissionPath.Scoped ? store : new ProtocolMaskedInboxStore(store, path, hangFinalization);

	/// <summary>
	/// The headline arm: an effect commits, the caller cancels as the handler returns, and the message is
	/// redelivered. The effect must have run once.
	/// </summary>
	public static async Task CancelAtHandlerReturn_RunsTheHandlerOnce(IInboxStore store, IInboxRowProbe probe, InboxAdmissionPath path)
	{
		var middleware = CreateMiddleware(OnPath(store, path));
		var messageId = NewId("cancel-at-return");
		var effects = 0;

		using var caller = new CancellationTokenSource();
		var first = await TryDeliverAsync(
			middleware,
			messageId,
			() =>
			{
				Interlocked.Increment(ref effects);
				caller.Cancel();
				return MessageResult.Success();
			},
			caller.Token).ConfigureAwait(false);

		var afterFirst = await probe.ReadAsync(messageId).ConfigureAwait(false);
		if (afterFirst is { Status: (int)InboxStatus.Processing, HasLease: true })
		{
			await probe.ExpireLeaseAsync(messageId).ConfigureAwait(false);
		}

		var redelivery = await TryDeliverAsync(
			middleware,
			messageId,
			() =>
			{
				Interlocked.Increment(ref effects);
				return MessageResult.Success();
			},
			CancellationToken.None).ConfigureAwait(false);

		var settled = await probe.ReadAsync(messageId).ConfigureAwait(false);
		var report = $"path={path}; first={first}; row after first={Describe(afterFirst)}; redelivery={redelivery}; "
			+ $"row after redelivery={Describe(settled)}; handler effects={effects}";

		effects.ShouldBe(1, $"a handler that completed must not run again because the caller cancelled as it returned. {report}");
		first.Outcome.ShouldBe(DeliveryOutcome.Succeeded, report);
		redelivery.Outcome.ShouldBe(DeliveryOutcome.Suppressed, report);
		settled.ShouldNotBeNull(report);
		settled.Status.ShouldBe((int)InboxStatus.Processed, report);
	}

	/// <summary>
	/// A handler that reports failure while the caller cancels: the caller must see the handler's own failed
	/// result, and the message must stay retryable.
	/// </summary>
	public static async Task CancelWithFailedResult_ReportsTheHandlersResult_AndStaysRetryable(
		IInboxStore store, IInboxRowProbe probe, InboxAdmissionPath path)
	{
		var middleware = CreateMiddleware(OnPath(store, path));
		var messageId = NewId("cancel-failed-result");
		var runs = 0;

		using var caller = new CancellationTokenSource();
		var first = await TryDeliverAsync(
			middleware,
			messageId,
			() =>
			{
				Interlocked.Increment(ref runs);
				caller.Cancel();
				return MessageResult.Failed("handler reported failure");
			},
			caller.Token).ConfigureAwait(false);

		var afterFirst = await probe.ReadAsync(messageId).ConfigureAwait(false);
		var retry = await TryDeliverAsync(middleware, messageId, () => { Interlocked.Increment(ref runs); return MessageResult.Success(); }, CancellationToken.None)
			.ConfigureAwait(false);

		var report = $"path={path}; first={first}; row after first={Describe(afterFirst)}; retry={retry}; runs={runs}";
		first.Outcome.ShouldBe(DeliveryOutcome.Failed, report);
		first.Error.ShouldBe("handler reported failure", report);
		retry.Outcome.ShouldBe(DeliveryOutcome.Succeeded, $"a failed handler must still be retried. {report}");
		runs.ShouldBe(2, report);
	}

	/// <summary>
	/// A handler that throws while the caller cancels: the caller must see the handler's exception, not a
	/// cancellation raised while recording it, and the message must stay retryable.
	/// </summary>
	public static async Task CancelWithHandlerException_SurfacesTheHandlersException_AndStaysRetryable(
		IInboxStore store, IInboxRowProbe probe, InboxAdmissionPath path)
	{
		var middleware = CreateMiddleware(OnPath(store, path));
		var messageId = NewId("cancel-throw");
		var runs = 0;

		using var caller = new CancellationTokenSource();
		var first = await TryDeliverAsync(
			middleware,
			messageId,
			() =>
			{
				Interlocked.Increment(ref runs);
				caller.Cancel();
				throw new InvalidOperationException("handler threw");
			},
			caller.Token).ConfigureAwait(false);

		var afterFirst = await probe.ReadAsync(messageId).ConfigureAwait(false);
		var retry = await TryDeliverAsync(middleware, messageId, () => { Interlocked.Increment(ref runs); return MessageResult.Success(); }, CancellationToken.None)
			.ConfigureAwait(false);

		var report = $"path={path}; first={first}; row after first={Describe(afterFirst)}; retry={retry}; runs={runs}";
		first.Outcome.ShouldBe(DeliveryOutcome.Threw, report);
		first.Exception.ShouldBeOfType<InvalidOperationException>(report);
		retry.Outcome.ShouldBe(DeliveryOutcome.Succeeded, $"a failed handler must still be retried. {report}");
		runs.ShouldBe(2, report);
	}

	/// <summary>LIVENESS: an uncancelled dispatch runs once and a redelivery is a settled duplicate.</summary>
	public static async Task Uncancelled_RunsOnce_AndRedeliveryIsADuplicate(IInboxStore store, IInboxRowProbe probe, InboxAdmissionPath path)
	{
		var middleware = CreateMiddleware(OnPath(store, path));
		var messageId = NewId("uncancelled");
		var runs = 0;

		var first = await TryDeliverAsync(middleware, messageId, () => { Interlocked.Increment(ref runs); return MessageResult.Success(); }, CancellationToken.None)
			.ConfigureAwait(false);
		var second = await TryDeliverAsync(middleware, messageId, () => { Interlocked.Increment(ref runs); return MessageResult.Success(); }, CancellationToken.None)
			.ConfigureAwait(false);
		var row = await probe.ReadAsync(messageId).ConfigureAwait(false);

		var report = $"path={path}; first={first}; second={second}; row={Describe(row)}; runs={runs}";
		first.Outcome.ShouldBe(DeliveryOutcome.Succeeded, report);
		second.Outcome.ShouldBe(DeliveryOutcome.Suppressed, report);
		runs.ShouldBe(1, report);
		row.ShouldNotBeNull(report);
		row.Status.ShouldBe((int)InboxStatus.Processed, report);
	}

	/// <summary>
	/// LIVENESS under a store that never answers the finalizing write, while the caller has cancelled (a host
	/// shutting down): the dispatch must still return, within the finalization bound, with the handler's result.
	/// </summary>
	public static async Task HungFinalization_ReturnsTheHandlersResultWithinTheBound(IInboxStore store, InboxAdmissionPath path)
	{
		var middleware = CreateMiddleware(OnPath(store, path, hangFinalization: true));
		var messageId = NewId("hung-finalize");
		using var caller = new CancellationTokenSource();

		var elapsed = Stopwatch.StartNew();
		var delivery = TryDeliverAsync(
			middleware,
			messageId,
			() =>
			{
				caller.Cancel();
				return MessageResult.Success();
			},
			caller.Token);

		var finished = await Task.WhenAny(delivery, Task.Delay(Deadline)).ConfigureAwait(false);
		finished.ShouldBe(delivery, $"path={path}: the dispatch did not return within {Deadline.TotalSeconds:F0}s of a finalizing write that never answers");

		var result = await delivery.ConfigureAwait(false);
		result.Outcome.ShouldBe(DeliveryOutcome.Succeeded, $"path={path}; {result}");
		elapsed.Elapsed.ShouldBeGreaterThanOrEqualTo(FinalizationBound - TimeSpan.FromMilliseconds(100), $"path={path}; returned before the bound");
	}

	/// <summary>
	/// A handler throws while the caller cancels and the write recording the failure never answers: the caller
	/// must still see the handler's exception, within the bound.
	/// </summary>
	public static async Task HungFailureWrite_SurfacesTheHandlersExceptionWithinTheBound(IInboxStore store, InboxAdmissionPath path)
	{
		var middleware = CreateMiddleware(OnPath(store, path, hangFinalization: true));
		using var caller = new CancellationTokenSource();

		var delivery = TryDeliverAsync(
			middleware,
			NewId("hung-fail"),
			() =>
			{
				caller.Cancel();
				throw new InvalidOperationException("handler threw");
			},
			caller.Token);

		var finished = await Task.WhenAny(delivery, Task.Delay(Deadline)).ConfigureAwait(false);
		finished.ShouldBe(delivery, $"path={path}: the dispatch did not return within {Deadline.TotalSeconds:F0}s of a failure write that never answers");

		var result = await delivery.ConfigureAwait(false);
		result.Outcome.ShouldBe(DeliveryOutcome.Threw, $"path={path}; {result}");
		result.Exception.ShouldBeOfType<InvalidOperationException>($"path={path}; {result}");
	}

	/// <summary>
	/// The other side of the guard: a caller that cancels before the message is admitted still stops it. Only
	/// a handler that has started is protected from the caller's cancellation.
	/// </summary>
	public static async Task CancelledBeforeAdmission_DoesNotRunTheHandler(IInboxStore store, IInboxRowProbe probe, InboxAdmissionPath path)
	{
		var middleware = CreateMiddleware(OnPath(store, path));
		var messageId = NewId("cancelled-before");
		var runs = 0;

		using var caller = new CancellationTokenSource();
		caller.Cancel();
		var delivery = await TryDeliverAsync(middleware, messageId, () => { Interlocked.Increment(ref runs); return MessageResult.Success(); }, caller.Token)
			.ConfigureAwait(false);
		var row = await probe.ReadAsync(messageId).ConfigureAwait(false);

		var report = $"path={path}; delivery={delivery}; row={Describe(row)}; runs={runs}";
		runs.ShouldBe(0, $"a caller that cancelled before admission must not have its handler run. {report}");
		delivery.Outcome.ShouldBe(DeliveryOutcome.Threw, report);
		delivery.Exception.ShouldBeAssignableTo<OperationCanceledException>(report);
	}

	/// <summary>
	/// A stage after the inbox refuses the message before any handler runs, then the same key arrives as an
	/// allowed message after the retry drain has run past its attempt limit. Reports what was stored and
	/// whether the allowed message is admitted.
	/// </summary>
	public static async Task<string> RefusedThenAllowed_AfterTheDrainIsExhausted(
		IInboxStore store, IInboxRowProbe probe, InboxAdmissionPath refusedOn, Exception refusal)
	{
		var refusingMiddleware = CreateMiddleware(OnPath(store, refusedOn));
		var messageId = NewId("refused");
		var runs = 0;

		var refused = await TryDeliverAsync(refusingMiddleware, messageId, () => throw refusal, CancellationToken.None).ConfigureAwait(false);
		var stored = await probe.ReadAsync(messageId).ConfigureAwait(false);

		const int maxAttempts = 3;
		var drains = 0;
		if (stored is not null)
		{
			await using var drain = CreateDrain(store, maxAttempts);
			for (; drains < maxAttempts + 2; drains++)
			{
				await probe.MakeDueForRetryAsync(messageId).ConfigureAwait(false);
				_ = await drain.DispatchPendingMessagesAsync(CancellationToken.None).ConfigureAwait(false);
			}
		}

		var afterDrain = await probe.ReadAsync(messageId).ConfigureAwait(false);

		var allowedOnSamePath = await TryDeliverAsync(
			refusingMiddleware, messageId, () => { Interlocked.Increment(ref runs); return MessageResult.Success(); }, CancellationToken.None)
			.ConfigureAwait(false);
		var afterAllowed = await probe.ReadAsync(messageId).ConfigureAwait(false);

		var report = $"refused on {refusedOn} by {refusal.GetType().Name}: delivery={refused}; stored={Describe(stored)}; "
			+ $"drains run={drains}; after drain={Describe(afterDrain)}; allowed redelivery={allowedOnSamePath}; "
			+ $"after allowed={Describe(afterAllowed)}; allowed handler runs={runs}";

		refused.Outcome.ShouldBe(DeliveryOutcome.Threw, report);
		refused.Exception.ShouldBeSameAs(refusal, report);
		allowedOnSamePath.Outcome.ShouldBe(DeliveryOutcome.Succeeded, $"a refused key must be admitted when it later arrives allowed. {report}");
		runs.ShouldBe(1, report);
		afterAllowed.ShouldNotBeNull(report);
		afterAllowed.Status.ShouldBe((int)InboxStatus.Processed, report);
		return report;
	}

	private static InboxProcessor CreateDrain(IInboxStore store, int maxAttempts)
	{
		var services = new ServiceCollection().AddMetrics().BuildServiceProvider();
		var processor = new InboxProcessor(
			Microsoft.Extensions.Options.Options.Create(new DrainOptions { MaxAttempts = maxAttempts }),
			store,
			services,
			new DispatchJsonSerializer(),
			NullLogger<InboxProcessor>.Instance,
			new PassThroughCircuitBreakers(),
			deadLetterQueue: NullDeadLetterQueue.Instance,
			backoffCalculator: new HourBackoff());
		processor.Init("finalization-arm");
		return processor;
	}

	private static string NewId(string prefix) => $"{prefix}-{Guid.NewGuid():N}";

	private static string Describe(InboxRawRow? row) =>
		row is null
			? "<no row>"
			: $"status={(InboxStatus)row.Status} type='{row.MessageType}' payloadBytes={row.PayloadLength} retries={row.RetryCount} lease={row.HasLease}";

	internal static async Task<Delivery> TryDeliverAsync(
		InboxMiddleware middleware, string messageId, Func<IMessageResult> handler, CancellationToken cancellationToken)
	{
		try
		{
			var result = await middleware.InvokeAsync(
				new Probe(),
				new MessageContext { MessageId = messageId },
				(_, _, _) => new ValueTask<IMessageResult>(handler()),
				cancellationToken).ConfigureAwait(false);

			var outcome = result.Succeeded
				? result.Disposition == MessageDisposition.SuppressedAsDuplicate ? DeliveryOutcome.Suppressed : DeliveryOutcome.Succeeded
				: DeliveryOutcome.Failed;
			return new Delivery(outcome, result.ErrorMessage, null);
		}
		catch (Exception ex)
		{
			return new Delivery(DeliveryOutcome.Threw, ex.Message, ex);
		}
	}

	internal enum DeliveryOutcome
	{
		Succeeded,
		Suppressed,
		Failed,
		Threw,
	}

	internal sealed record Delivery(DeliveryOutcome Outcome, string? Error, Exception? Exception)
	{
		public override string ToString() => Exception is null ? $"{Outcome}({Error})" : $"{Outcome}({Exception.GetType().Name}: {Error})";
	}

	internal sealed class Probe : IDispatchMessage;

	/// <summary>
	/// Keeps an entry the drain just failed out of the rest of that drain's run; the arm makes it due again
	/// between runs by moving its attempt times on the row, so no run waits on a clock.
	/// </summary>
	private sealed class HourBackoff : IBackoffCalculator
	{
		public TimeSpan CalculateDelay(int attempt) => TimeSpan.FromHours(1);
	}

	private sealed class PassThroughCircuitBreakers : ITransportCircuitBreakerRegistry
	{
		public ICircuitBreakerPolicy GetOrCreate(string transportName) => Policy.Instance;

		public ICircuitBreakerPolicy GetOrCreate(string transportName, CircuitBreakerOptions options) => Policy.Instance;

		public ICircuitBreakerPolicy? TryGet(string transportName) => Policy.Instance;

		private sealed class Policy : ICircuitBreakerPolicy
		{
			public static Policy Instance { get; } = new();

			public CircuitState State => CircuitState.Closed;

			public Task<TResult> ExecuteAsync<TResult>(Func<CancellationToken, Task<TResult>> action, CancellationToken cancellationToken) =>
				action(cancellationToken);

			public Task<TResult> ExecuteAsync<TResult>(
				Func<CancellationToken, Task<TResult>> action, Func<TResult, bool> isFailure, CancellationToken cancellationToken) =>
				action(cancellationToken);

			public Task ResetAsync(CancellationToken cancellationToken) => Task.CompletedTask;
		}
	}

	/// <summary>
	/// Forwards to a real store while declaring only one admission protocol, so the middleware takes that
	/// path against real persistence. Optionally makes the finalizing write wait until its token is cancelled.
	/// </summary>
	private sealed class ProtocolMaskedInboxStore(IInboxStore inner, InboxAdmissionPath path, bool hangFinalization)
		: IInboxStore, ILeasedInboxStore, IClaimableInboxStore, IInboxStoreCapabilities
	{
		private ILeasedInboxStore Leased => (ILeasedInboxStore)inner;

		private IClaimableInboxStore Claimable => (IClaimableInboxStore)inner;

		public bool SupportsClaim => path == InboxAdmissionPath.Claim;

		public bool SupportsLeasedClaim => path == InboxAdmissionPath.Lease;

		public bool SupportsProcessingTracking => false;

		public bool SupportsTransactional => false;

		public bool SupportsScopedTransactional => false;

		public bool SupportsBackoffScheduling => false;

		public ValueTask<InboxEntry> CreateEntryAsync(
			string messageId, string handlerType, string messageType, byte[] payload, IDictionary<string, object> metadata, CancellationToken cancellationToken) =>
			inner.CreateEntryAsync(messageId, handlerType, messageType, payload, metadata, cancellationToken);

		public async ValueTask MarkProcessedAsync(string messageId, string handlerType, CancellationToken cancellationToken)
		{
			await HangIfAskedAsync(cancellationToken).ConfigureAwait(false);
			await inner.MarkProcessedAsync(messageId, handlerType, cancellationToken).ConfigureAwait(false);
		}

		public ValueTask<bool> TryMarkAsProcessedAsync(string messageId, string handlerType, CancellationToken cancellationToken) =>
			inner.TryMarkAsProcessedAsync(messageId, handlerType, cancellationToken);

		public ValueTask<bool> IsProcessedAsync(string messageId, string handlerType, CancellationToken cancellationToken) =>
			inner.IsProcessedAsync(messageId, handlerType, cancellationToken);

		public ValueTask<InboxEntry?> GetEntryAsync(string messageId, string handlerType, CancellationToken cancellationToken) =>
			inner.GetEntryAsync(messageId, handlerType, cancellationToken);

		public ValueTask<InboxMarkFailedOutcome> MarkFailedAsync(string messageId, string handlerType, string errorMessage, CancellationToken cancellationToken) =>
			inner.MarkFailedAsync(messageId, handlerType, errorMessage, cancellationToken);

		public ValueTask<LeaseToken?> TryAcquireLeaseAsync(string messageId, string handlerType, TimeSpan leaseDuration, CancellationToken cancellationToken) =>
			Leased.TryAcquireLeaseAsync(messageId, handlerType, leaseDuration, cancellationToken);

		public ValueTask<InboxRetryLease?> TryAcquireRetryLeaseAsync(string messageId, string handlerType, TimeSpan leaseDuration,
			int maxAttempts, DateTimeOffset lastAttemptBefore, CancellationToken cancellationToken) =>
			Leased.TryAcquireRetryLeaseAsync(messageId, handlerType, leaseDuration, maxAttempts, lastAttemptBefore, cancellationToken);

		public ValueTask<InboxRetryLease?> TryAcquireRecoveryLeaseAsync(string messageId, string handlerType, TimeSpan leaseDuration,
			DateTimeOffset lastAttemptBefore, CancellationToken cancellationToken) =>
			Leased.TryAcquireRecoveryLeaseAsync(messageId, handlerType, leaseDuration, lastAttemptBefore, cancellationToken);

		public async ValueTask<bool> RecordRecoveryDispositionAsync(string messageId, string handlerType, InboxRetryLease lease,
			InboxRecoveryDisposition disposition, bool recordFailure, string errorMessage, CancellationToken cancellationToken)
		{
			await HangIfAskedAsync(cancellationToken).ConfigureAwait(false);
			return await Leased.RecordRecoveryDispositionAsync(messageId, handlerType, lease, disposition,
				recordFailure, errorMessage, cancellationToken).ConfigureAwait(false);
		}

		public async ValueTask<bool> FailRetryAsync(string messageId, string handlerType, InboxRetryLease lease,
			string errorMessage, DateTimeOffset? nextAttemptAt, CancellationToken cancellationToken)
		{
			await HangIfAskedAsync(cancellationToken).ConfigureAwait(false);
			return await Leased.FailRetryAsync(messageId, handlerType, lease, errorMessage, nextAttemptAt, cancellationToken).ConfigureAwait(false);
		}

		public async ValueTask<bool> CompleteAsync(string messageId, string handlerType, LeaseToken lease, CancellationToken cancellationToken)
		{
			await HangIfAskedAsync(cancellationToken).ConfigureAwait(false);
			return await Leased.CompleteAsync(messageId, handlerType, lease, cancellationToken).ConfigureAwait(false);
		}

		public async ValueTask<bool> FailAsync(string messageId, string handlerType, LeaseToken lease, string errorMessage, CancellationToken cancellationToken)
		{
			await HangIfAskedAsync(cancellationToken).ConfigureAwait(false);
			return await Leased.FailAsync(messageId, handlerType, lease, errorMessage, cancellationToken).ConfigureAwait(false);
		}

		public ValueTask<bool> TryClaimAsync(string messageId, string handlerType, CancellationToken cancellationToken) =>
			Claimable.TryClaimAsync(messageId, handlerType, cancellationToken);

		public async ValueTask ReleaseAsync(string messageId, string handlerType, CancellationToken cancellationToken)
		{
			await HangIfAskedAsync(cancellationToken).ConfigureAwait(false);
			await Claimable.ReleaseAsync(messageId, handlerType, cancellationToken).ConfigureAwait(false);
		}

		private async Task HangIfAskedAsync(CancellationToken cancellationToken)
		{
			if (hangFinalization)
			{
				await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
			}
		}
	}
}
