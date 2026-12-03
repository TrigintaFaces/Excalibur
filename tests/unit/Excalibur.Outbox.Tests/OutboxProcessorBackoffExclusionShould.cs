// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Reflection;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.ErrorHandling;
using Excalibur.Dispatch.Serialization;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using DeliveryOutboxOptions = Excalibur.Dispatch.Options.Delivery.OutboxDeliveryOptions;

namespace Excalibur.Outbox.Tests;

// Sprint 849 / Lane R3 (gejhft+ffxglb), CB-open exclusion — a HARD FR-R3 acceptance criterion (PdM ruling
// 15395, SA 15396, Reviewer 15394). A backoff delay (NextAttemptAt) MUST be scheduled ONLY on a GENUINE delivery
// failure (the failedToRetry tuple's ApplyBackoff:true). A transient circuit-breaker-open short-circuit
// (ApplyBackoff:false) MUST stay on the plain MarkFailedAsync — attempt unchanged, NO NextAttemptAt — so a
// throttling delay is never imposed for a failure the message never actually caused.
//
// This is the discriminating (anti-vacuity) lock: without it, a vacuous "schedule backoff on EVERY failed
// message" implementation passes all the other R2/R3 facts (enforce-invariants-structurally). The discriminator
// lives in OutboxProcessor.PerformBatchDatabaseOperationsAsync, which routes applyBackoff ?
// MarkFailedForClaimAsync(...) : MarkFailedAsync(...). RED pre-fix: the failedToRetry tuple had no
// ApplyBackoff element and MarkFailedWithBackoffAsync / IBackoffSchedulableOutboxStore did not exist.
[Trait("Category", "Unit")]
[Trait("Component", "Outbox")]
public sealed class OutboxProcessorBackoffExclusionShould : UnitTestBase
{
	private static readonly MethodInfo PerformBatchDatabaseOperationsAsyncMethod = typeof(OutboxProcessor)
		.GetMethod("PerformBatchDatabaseOperationsAsync", BindingFlags.NonPublic | BindingFlags.Instance)
		?? throw new InvalidOperationException("Expected private PerformBatchDatabaseOperationsAsync method.");

	[Fact]
	public async Task ScheduleBackoffOnGenuineFailure_ButNotOnACircuitBreakerOpenTransient()
	{
		// A store that CAN schedule backoff, so the genuine-failure path routes to MarkFailedWithBackoffAsync.
		var store = A.Fake<IOutboxStore>(f => f
			.Implements<IDeadLetterableOutboxStore>().Implements<IClaimScopedOutboxStore>().Implements<IClaimScopedDeadLetterableOutboxStore>()
			.Implements<IBackoffSchedulableOutboxStore>());

		// FIXTURE HONESTY (l0qpxo seam migration). OutboxProcessor now resolves backoff via
		// _outboxStore.GetService(typeof(IBackoffSchedulableOutboxStore)), not an `is`-cast. A bare fake answers
		// GetService with a dummy that is NOT the interface, so the branch never routes and this arm false-REDs
		// against correct code. A real store returns itself for a capability it implements; the fake must too.
		A.CallTo(() => store.GetService(A<Type>._))
			.ReturnsLazily((Type serviceType) => serviceType.IsInstanceOfType(store) ? store : null);

		await using var processor = CreateProcessor(store);

		// Two failures in one batch: one GENUINE (ApplyBackoff:true), one CB-open transient (ApplyBackoff:false).
		await InvokePrivateAsync(
			PerformBatchDatabaseOperationsAsyncMethod,
			processor,
			new List<string>(),
			new List<(string, string?, int, bool)> { ("genuine-fail", "claim-genuine-fail", 2, true), ("cb-open-transient", "claim-cb-open-transient", 2, false) },
			new List<(string, int)>(),
			CancellationToken.None);

		var schedulable = (IClaimScopedOutboxStore)store;
		ClaimCompletionFixture.AssertNoLegacyWrites(store);
		A.CallTo(() => ((IBackoffSchedulableOutboxStore)store).MarkFailedWithBackoffAsync(A<string>._, A<string>._, A<int>._, A<DateTimeOffset>._, A<CancellationToken>._)).MustNotHaveHappened();

		// Genuine failure → backoff scheduled (NextAttemptAt), NOT a plain mark-failed.
		A.CallTo(() => schedulable.MarkFailedWithBackoffAsync(
				"genuine-fail", ErrorConstants.RetryAttempt, 2, A<DateTimeOffset>._, "claim-genuine-fail", A<CancellationToken>._))
			.MustHaveHappenedOnceExactly();
		A.CallTo(() => store.MarkFailedAsync("genuine-fail", A<string>._, A<int>._, A<CancellationToken>._))
			.MustNotHaveHappened();

		A.CallTo(() => schedulable.MarkFailedAsync("genuine-fail", A<string>._, 2, "claim-genuine-fail", A<CancellationToken>._)).MustNotHaveHappened();

		// CB-open transient → plain mark-failed (attempt unchanged), NO backoff scheduled. This is the
		// discriminator a vacuous "always schedule" impl would violate.
		A.CallTo(() => ((IClaimScopedOutboxStore)store).MarkFailedAsync(
				"cb-open-transient", ErrorConstants.RetryAttempt, 2, "claim-cb-open-transient", A<CancellationToken>._))
			.MustHaveHappenedOnceExactly();
		A.CallTo(() => schedulable.MarkFailedWithBackoffAsync(
				"cb-open-transient", A<string>._, 2, A<DateTimeOffset>._, "claim-cb-open-transient", A<CancellationToken>._))
			.MustNotHaveHappened();
	}

	private static OutboxProcessor CreateProcessor(IOutboxStore outboxStore)
	{
		var options = Options.Create(new DeliveryOutboxOptions
		{
			QueueCapacity = 8,
			ProducerBatchSize = 1,
			ConsumerBatchSize = 1,
			PerRunTotal = 1,
			MaxAttempts = 3,
			EnableBatchDatabaseOperations = true,
		});

		return new OutboxProcessor(
			options,
			outboxStore,
			new DispatchJsonSerializer(),
			MeteredServiceProvider.With(A.Fake<IServiceProvider>()),
			NullLogger<OutboxProcessor>.Instance,
			envelopeDeserializer: null,
			deadLetterQueue: Excalibur.Dispatch.ErrorHandling.NullDeadLetterQueue.Instance,
			circuitBreakerRegistry: PassThroughCircuitBreakerRegistry.Instance);
	}

	private static async Task InvokePrivateAsync(MethodInfo method, object target, params object?[] args)
	{
		try
		{
			using var tenure = new OutboxProcessor.ProcessorTenure(false, null, CancellationToken.None);
			var invocationArgs = new object?[args.Length + 1];
			invocationArgs[0] = tenure;
			Array.Copy(args, 0, invocationArgs, 1, args.Length);
			ClaimCompletionFixture.AdaptEvidenceBuckets(method, invocationArgs);
			var task = (Task?)method.Invoke(target, invocationArgs)
				?? throw new InvalidOperationException($"Expected Task return from '{method.Name}'.");
			await task;
		}
		catch (TargetInvocationException ex) when (ex.InnerException is not null)
		{
			throw ex.InnerException;
		}
	}
}
