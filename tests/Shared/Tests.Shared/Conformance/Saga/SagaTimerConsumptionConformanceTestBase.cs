// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Messaging;
using Excalibur.Saga;
using Excalibur.Saga.Abstractions;
using Excalibur.Saga.DependencyInjection;
using Excalibur.Saga.Orchestration;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using Shouldly;

using Tests.Shared.Helpers;

using Xunit;

namespace Tests.Shared.Conformance.Saga;
/// <summary>
/// Conformance kit for timer CONSUMPTION, shared by every recovery-capable timeout store: a fired timer that a
/// saga handler acted on is consumed in the same commit, so a redelivery does not run it again and the
/// receiver's retained authority for it stays bounded however many timers a long-lived saga fires.
/// </summary>
/// <remarks>
/// To bind a provider: derive, register its saga and timeout stores in <see cref="ConfigureProvider"/>, and
/// count its retained per-timer authority in <see cref="CountRetainedTimerAuthorityAsync"/>.
/// </remarks>
public abstract class SagaTimerConsumptionConformanceTestBase : IAsyncLifetime
{
	private readonly List<ServiceProvider> _providers = [];

	/// <summary>Registers the provider's saga state and timeout stores through its shipped saga builder.</summary>
	/// <param name="services">The container to register into; a tenant context is already registered.</param>
	/// <param name="leaseSeconds">The timeout lease the store must use.</param>
	/// <param name="configureSaga">Applied to the saga builder AFTER the provider, as a consumer would call
	/// <c>WithTimeouts()</c> after <c>UseX()</c>.</param>
	protected abstract void ConfigureProvider(IServiceCollection services, int leaseSeconds, Action<ISagaBuilder> configureSaga);

	/// <summary>Prepares storage before each arm (provisioning from the shipped schema where there is one).</summary>
	protected abstract Task InitializeStorageAsync();

	/// <summary>Removes every timeout scope and saga row the arms wrote.</summary>
	protected abstract Task CleanupAsync();

	/// <summary>Counts the receiver authority the store retains for one saga scope's timers: document entries
	/// or rows, whichever the provider keeps per timer.</summary>
	/// <param name="store">The provider's timeout store, as registered.</param>
	/// <param name="tenantId">The tenant the scope's timers were stamped with.</param>
	/// <param name="sagaId">The saga.</param>
	protected abstract Task<int> CountRetainedTimerAuthorityAsync(ISagaTimeoutStore store, string tenantId, Guid sagaId);

	/// <inheritdoc/>
	public async ValueTask InitializeAsync()
	{
		await InitializeStorageAsync().ConfigureAwait(false);
		await CleanupAsync().ConfigureAwait(false);
	}

	/// <inheritdoc/>
	public async ValueTask DisposeAsync()
	{
		foreach (var provider in _providers) { await provider.DisposeAsync().ConfigureAwait(false); }
		await CleanupAsync().ConfigureAwait(false);
		GC.SuppressFinalize(this);
	}

	/// <summary>Builds a fresh container (a fresh "process") for one tenant and returns its timeout store.</summary>
	protected ISagaTimeoutStore NewStore(string tenant = "hold-tenant", int leaseSeconds = 120) =>
		NewProvider(tenant, leaseSeconds).GetRequiredService<ISagaTimeoutStore>();

	private protected ServiceProvider NewProvider(string tenant, int leaseSeconds, ILoggerProvider? logs = null)
	{
		var services = new ServiceCollection();
		services.AddLogging(logging => { if (logs is not null) { logging.AddProvider(logs); } });
		services.AddSingleton<ITenantContext>(new FixedTenant(tenant));
		ConfigureProvider(services, leaseSeconds, saga => saga.WithTimeouts());
		var provider = services.BuildServiceProvider();
		_providers.Add(provider);
		return provider;
	}

	/// <summary>
	/// A fired timer whose handler ran is consumed: its authority is dropped from the scope document, so the
	/// document stays bounded however many timers a long-lived saga fires, and a later redelivery of it does
	/// not run the handler again. The redelivery carries a fresh delivery id, which is what a redelivery looks
	/// like once the saga's bounded dedup set has evicted the original entry.
	/// </summary>
	[Fact]
	public async Task Recovery_ConsumeAFiredTimer_SoItsAuthorityIsPrunedAndARedeliveryDoesNotRunItAgain()
	{
		var token = CancellationToken.None;
		using var harness = NewHarness(TenantDefaults.DefaultTenantId);
		var id = Guid.NewGuid();
		await harness.HandleAsync(new(id.ToString(), "one"), Guid.NewGuid().ToString("N"), token);

		const int fired = 6;
		ClaimedSagaTimeout? first = null;
		for (var round = 0; round < fired; round++)
		{
			var claim = (await harness.Timers.ClaimDueTimeoutsAsync(DateTimeOffset.MaxValue, 1, token)).ShouldHaveSingleItem();
			first ??= claim;
			await harness.HandleTimeoutAsync(new FiredTimeout(id.ToString()), claim, claim.Timeout.TimeoutId, token);
			_ = await harness.Timers.MarkDeliveredAsync(claim, token);
		}
		harness.Counter.Fired.ShouldBe(fired, "every fired timer's handler must run once");

		await harness.HandleTimeoutAsync(new FiredTimeout(id.ToString()), first!, Guid.NewGuid().ToString("N"), token);
		harness.Counter.Fired.ShouldBe(fired, "a redelivered timer whose handler already ran must not run it again");

		(await CountRetainedTimerAuthorityAsync(harness.Timers, first!.Timeout.TenantId, id)).ShouldBeLessThanOrEqualTo(2,
			"a consumed timer's authority is pruned, so retained authority does not grow with every timer that fires");
	}

	/// <summary>
	/// The liveness partner of consumption: a timer retired into a queue whose handler has not run yet is not
	/// pruned by later batches. Its delivery stays current, so when the handler does run it is not dropped.
	/// </summary>
	[Fact]
	public async Task Recovery_KeepARetiredButUnhandledTimerCurrentAcrossLaterBatches()
	{
		var token = CancellationToken.None;
		using var harness = NewHarness(TenantDefaults.DefaultTenantId);
		var id = Guid.NewGuid();
		await harness.HandleAsync(new(id.ToString(), "one"), Guid.NewGuid().ToString("N"), token);
		var queued = (await harness.Timers.ClaimDueTimeoutsAsync(DateTimeOffset.MaxValue, 1, token)).ShouldHaveSingleItem();
		(await harness.Timers.MarkDeliveredAsync(queued, token)).ShouldBe(SagaTimeoutRetirementOutcome.Retired);

		await harness.HandleAsync(new(id.ToString(), "one"), Guid.NewGuid().ToString("N"), token);
		await harness.HandleAsync(new(id.ToString(), "one"), Guid.NewGuid().ToString("N"), token);

		(await harness.Receiver.IsTimeoutDeliveryCurrentAsync(queued.OwnedDelivery.ShouldNotBeNull(), token)).ShouldBeTrue(
			"queue acceptance is not cancellation: later batches must not prune a timer whose handler has not run");
		await harness.HandleTimeoutAsync(new FiredTimeout(id.ToString()), queued, queued.Timeout.TimeoutId, token);
		harness.Counter.Fired.ShouldBe(1, "the queued delivery's handler still runs once it arrives");
	}

	private protected RecoveryHarness NewHarness(string tenant)
	{
		var provider = NewProvider(tenant, 120);
		return new RecoveryHarness(provider.GetRequiredKeyedService<ISagaStore>("default"), provider.GetRequiredService<ISagaTimeoutStore>(), tenant);
	}

	private protected sealed class FixedTenant(string tenantId) : ITenantContext
	{
		public string? TenantId { get; } = tenantId;

		public bool HasTenant => true;
	}

	private protected sealed record RecoveryEvent(string SagaId, string Mode) : ISagaEvent
	{
		public string? StepId => null;
	}

	private protected sealed class RecoveryTimeout;

	private protected sealed record FiredTimeout(string SagaId) : ISagaEvent
	{
		public string? StepId => null;
	}

	private protected sealed class RecoveryCounter
	{
		internal int Handlers { get; set; }

		internal int Fired { get; set; }
	}

	private protected sealed class RecoverySaga(DurableTimeoutConformanceState state, IDispatcher dispatcher, ILogger<RecoverySaga> logger, RecoveryCounter counter)
		: SagaBase<DurableTimeoutConformanceState>(state, dispatcher, logger)
	{
		public override bool HandlesEvent(object eventMessage) => eventMessage is RecoveryEvent or FiredTimeout;

		public override async Task<SagaEventOutcome> HandleAsync(object eventMessage, CancellationToken cancellationToken)
		{
			if (eventMessage is FiredTimeout)
			{
				// A long-lived saga: every fired timer schedules the next one.
				counter.Fired++;
				State.Ids.Add(await RequestTimeoutAsync<RecoveryTimeout>(TimeSpan.Zero, cancellationToken));
				return SagaEventOutcome.Handled;
			}

			counter.Handlers++;
			var message = (RecoveryEvent)eventMessage;
			if (message.Mode == "cancel-all-schedule") { await MarkCompletedAsync(cancellationToken); }
			var first = await RequestTimeoutAsync<RecoveryTimeout>(TimeSpan.Zero, cancellationToken);
			State.Ids.Add(first);
			if (message.Mode == "two") { State.Ids.Add(await RequestTimeoutAsync<RecoveryTimeout>(TimeSpan.Zero, cancellationToken)); }
			if (message.Mode == "schedule-cancel") { await CancelTimeoutAsync(first, cancellationToken); }
			return SagaEventOutcome.Handled;
		}
	}

	private protected sealed class RecoveryHarness : IDisposable
	{
		private readonly ServiceProvider _provider;

		internal RecoveryHarness(ISagaStore states, ISagaTimeoutStore timers, string tenant)
		{
			States = states;
			Timers = timers;
			Tap = new RecoveryTap(timers);
			var services = new ServiceCollection(); services.AddLogging();
			services.AddSingleton<ITenantContext>(new FixedTenant(tenant)); services.AddSingleton<ISagaTimeoutStore>(Tap);
			services.AddSingleton(Counter); services.AddSingleton(FakeItEasy.A.Fake<IDispatcher>());
			_provider = services.BuildServiceProvider();
		}

		internal ISagaStore States { get; }

		internal ISagaTimeoutStore Timers { get; }

		internal ISagaTimerRecoveryStore Receiver => Tap.Receiver;

		internal RecoveryTap Tap { get; }

		internal RecoveryCounter Counter { get; } = new();

		internal async Task HandleAsync(RecoveryEvent message, string delivery, CancellationToken cancellationToken)
		{
			using var coordinator = new SagaCoordinator(_provider, States, Options.Create(new SagaOptions()), NullLogger<SagaCoordinator>.Instance);
			await coordinator.HandleEventInternalAsync<RecoverySaga, DurableTimeoutConformanceState>(new MessageContext(message, _provider) { MessageId = delivery },
				message, new SagaInfo(typeof(RecoverySaga), typeof(DurableTimeoutConformanceState)).StartsWith<RecoveryEvent>(), cancellationToken);
		}

		/// <summary>Delivers a claimed timer to the saga the way the delivery service does: its original
		/// authority written onto the context, under the given delivery id.</summary>
		internal async Task HandleTimeoutAsync(FiredTimeout message, ClaimedSagaTimeout claim, string delivery, CancellationToken cancellationToken)
		{
			using var coordinator = new SagaCoordinator(_provider, States, Options.Create(new SagaOptions()), NullLogger<SagaCoordinator>.Instance);
			var context = new MessageContext(message, _provider) { MessageId = delivery };
			SagaTimeoutDeliveryMetadata.Write(context, claim.OwnedDelivery.ShouldNotBeNull());
			await coordinator.HandleEventInternalAsync<RecoverySaga, DurableTimeoutConformanceState>(context, message,
				new SagaInfo(typeof(RecoverySaga), typeof(DurableTimeoutConformanceState)).StartsWith<RecoveryEvent>(), cancellationToken);
		}

		public void Dispose() => _provider.Dispose();
	}

	private protected sealed class RecoveryTap(ISagaTimeoutStore inner) : ISagaTimeoutStore, ISagaTimerRecoveryStore
	{
		internal ISagaTimerRecoveryStore Receiver => inner.GetService(typeof(ISagaTimerRecoveryStore)) as ISagaTimerRecoveryStore
			?? throw new InvalidOperationException("The provider's timeout store must supply recovery.");

		internal List<SagaTimerRecoveryJournal> Journals { get; } = [];

		internal Func<SagaTimerRecoveryJournal, Task>? BeforeApply { get; set; }

		public async ValueTask<SagaTimerRecoveryApplyResult> ApplyAsync(SagaTimerRecoveryJournal journal, CancellationToken cancellationToken)
		{
			Journals.Add(journal);
			var before = BeforeApply; BeforeApply = null;
			if (before is not null) { await before(journal); }
			return await Receiver.ApplyAsync(journal, cancellationToken);
		}

		public ValueTask<SagaTimerRecoveryFence> ObserveFenceAsync(SagaTimerRecoveryDomain domain, CancellationToken cancellationToken) => Receiver.ObserveFenceAsync(domain, cancellationToken);
		public ValueTask<bool> IsTimeoutDeliveryCurrentAsync(SagaTimeoutDeliveryIdentity delivery, CancellationToken cancellationToken) => Receiver.IsTimeoutDeliveryCurrentAsync(delivery, cancellationToken);
		public Task ScheduleTimeoutAsync(SagaTimeout timeout, CancellationToken cancellationToken) => inner.ScheduleTimeoutAsync(timeout, cancellationToken);
		public Task CancelTimeoutAsync(string sagaId, string timeoutId, CancellationToken cancellationToken) => inner.CancelTimeoutAsync(sagaId, timeoutId, cancellationToken);
		public Task CancelAllTimeoutsAsync(string sagaId, CancellationToken cancellationToken) => inner.CancelAllTimeoutsAsync(sagaId, cancellationToken);
		public Task<IReadOnlyList<ClaimedSagaTimeout>> ClaimDueTimeoutsAsync(DateTimeOffset asOf, int batchSize, CancellationToken cancellationToken) => inner.ClaimDueTimeoutsAsync(asOf, batchSize, cancellationToken);
		public Task<IReadOnlyList<SagaTimeout>> GetDueTimeoutsAsync(DateTimeOffset asOf, CancellationToken cancellationToken) => inner.GetDueTimeoutsAsync(asOf, cancellationToken);
		public Task<SagaTimeoutRetirementOutcome> MarkDeliveredAsync(ClaimedSagaTimeout claim, CancellationToken cancellationToken) => inner.MarkDeliveredAsync(claim, cancellationToken);
	}
}
