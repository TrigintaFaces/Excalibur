// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Delivery.Registry;
using Excalibur.Dispatch.Resilience;
using Excalibur.Dispatch.Serialization;

using FakeItEasy;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using Shouldly;

using DeliveryInboxOptions = Excalibur.Dispatch.Options.Delivery.InboxOptions;

namespace Excalibur.Outbox.Tests;

/// <summary>
/// Binds the deduplication identity to the entry's own tenant, through the DRAIN rather than through the
/// private helper.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why this suite exists separately from the unit arms.</b> The arms in
/// <c>InboxProcessorDeduplicationShould</c> reach the private helper by reflection and prove the identity
/// is composed from all three terms. They cannot prove the term that reaches the store is the ENTRY's
/// tenant, because the helper is handed whatever the caller passes. Only the drain binds that value, and
/// the drain is where the hazard lives: its read spans every tenant, so one batch can contain two
/// tenants' entries for the same <c>(MessageId, HandlerType)</c>.
/// </para>
/// <para>
/// <b>The scenario is inverted deliberately, and the reason is a fixture limitation worth recording.</b>
/// The natural arrangement is two entries, same message id, same handler, different tenants, drained
/// together. The in-memory inbox store keys an entry on <c>(MessageId, HandlerType)</c> and the tenant is
/// assigned after creation, so two such entries CANNOT COEXIST in it: that fixture state is
/// unconstructible here, not merely inconvenient. So instead the deduplication store is pre-seeded with
/// the OTHER tenant's identity and the entry under test is drained against it. The discrimination is the
/// same -- a key that omits the tenant collides, a key that carries it does not -- and the arrangement is
/// one the fixture can actually reach.
/// </para>
/// <para>
/// <b>Safety and liveness, both arms, because the safety half alone is satisfied by a drain that never
/// suppresses anything.</b> The first arm proves another tenant's record does not consume this entry; the
/// second proves this entry's OWN record still does. A fix that simply stopped consulting the store would
/// pass the first and fail the second.
/// </para>
/// <para>
/// <b>RED-PROVEN, and the mutant that works is TWO-PART. Read this before planting a one-sided one.</b>
/// The defect these arms exist for is a COLLISION: the pre-fix code WROTE the bare message id and READ
/// the bare message id, so one tenant's record matched another tenant's lookup. Mutating only the
/// production identity therefore does NOT reproduce it -- production then reads a bare id while this
/// suite seeds a composed one, nothing matches, every entry dispatches, and the cross-tenant arm passes
/// for the opposite of its intended reason while the suppression arm fails. That was measured, not
/// imagined; it is what a one-sided mutant actually does here.
/// </para>
/// <para>
/// The mutant that discriminates makes BOTH sides pre-fix: return the bare <c>messageId</c> from
/// <c>InboxProcessor.DeduplicationIdentity</c> AND seed this suite with the bare <c>SharedMessageId</c>.
/// Measured in a detached worktree at <c>0849fa671b</c>:
/// <c>DispatchTheEntry_WhenAnotherTenantAlreadyRecorded...</c> goes RED because the foreign record now
/// collides, while <c>SuppressTheEntry_WhenItsOwnTenantAlreadyRecorded...</c> stays GREEN. That
/// asymmetry is the proof: both going red would only show deduplication was broken wholesale and would
/// say nothing about the tenant term.
/// </para>
/// <para>
/// <b>The general lesson, because it is not specific to this suite:</b> when a defect lives in the
/// AGREEMENT between a write and a read, a mutation confined to one side tests neither. The test owns
/// half the mechanism.
/// </para>
/// </remarks>
public sealed class InboxProcessorCrossTenantDeduplicationShould
{
	private const string SharedMessageId = "cross-tenant-probe";
	private const string OwningTenant = "tenant-owning";
	private const string ForeignTenant = "tenant-foreign";

	private static readonly string HandlerTypeName = typeof(CrossTenantProbeHandler).FullName!;
	private static readonly string MessageTypeName = typeof(CrossTenantProbeMessage).FullName!;

	[Fact]
	public async Task DispatchTheEntry_WhenAnotherTenantAlreadyRecordedTheSameMessageAndHandler()
	{
		// Arrange: the FOREIGN tenant has already processed (SharedMessageId, HandlerTypeName).
		await using var harness = await CrossTenantHarness
			.CreateAsync(entryTenantId: OwningTenant, seedIdentityForTenant: ForeignTenant)
			.ConfigureAwait(true);

		// Act
		await harness.DrainAsync().ConfigureAwait(true);

		// Assert: the owning tenant's obligation is untouched by the foreign record.
		harness.DispatchCount.ShouldBe(
			1,
			"another tenant's deduplication record consumed this entry. The deduplication identity must "
			+ "carry the entry's own TenantId: the drain's read spans every tenant, so a key short of that "
			+ "term lets one tenant's success finalize another tenant's entry Processed with no invocation, "
			+ "durably and with no error raised.");
	}

	[Fact]
	public async Task SuppressTheEntry_WhenItsOwnTenantAlreadyRecordedTheSameMessageAndHandler()
	{
		// The liveness pair. Without this arm, a fix that stopped consulting the deduplication store at all
		// would satisfy the arm above and silently remove the suppression the store exists to provide.
		await using var harness = await CrossTenantHarness
			.CreateAsync(entryTenantId: OwningTenant, seedIdentityForTenant: OwningTenant)
			.ConfigureAwait(true);

		await harness.DrainAsync().ConfigureAwait(true);

		harness.DispatchCount.ShouldBe(
			0,
			"the entry's own tenant had already recorded this (MessageId, HandlerType), so the drain must "
			+ "suppress it. If this arm fails while the cross-tenant arm passes, deduplication is not "
			+ "happening at all rather than happening per tenant.");
	}

	private sealed record CrossTenantProbeMessage(string Id) : IDispatchMessage;

	private sealed class CrossTenantProbeHandler;

	private sealed class CrossTenantHarness(ServiceProvider provider, InboxProcessor processor) : IAsyncDisposable
	{
		public int DispatchCount { get; private set; }

		public static async Task<CrossTenantHarness> CreateAsync(string entryTenantId, string seedIdentityForTenant)
		{
			MessageTypeRegistry.RegisterType<CrossTenantProbeMessage>();

			var services = new ServiceCollection();
			_ = services.AddLogging();
			_ = services.AddInMemoryInboxStore();

			var dispatcher = A.Fake<IDispatcher>();
			_ = services.AddScoped(_ => dispatcher);
			var provider = services.BuildServiceProvider();

			var harnessRef = new CrossTenantHarness(provider, null!);
			_ = A.CallTo(() => dispatcher.DispatchAsync(
					A<IDispatchMessage>._, A<IMessageContext>._, A<CancellationToken>._))
				.ReturnsLazily(() =>
				{
					harnessRef.DispatchCount++;
					return new ValueTask<IMessageResult>(MessageResult.Success());
				});

			var inner = provider.GetRequiredKeyedService<IInboxStore>("inmemory");
			var payload = Encoding.UTF8.GetBytes(
				JsonSerializer.Serialize(new CrossTenantProbeMessage(SharedMessageId)));

			_ = await inner.CreateEntryAsync(
				SharedMessageId, HandlerTypeName, MessageTypeName, payload,
				new Dictionary<string, object>(StringComparer.Ordinal), CancellationToken.None)
				.ConfigureAwait(false);

			// Put the entry in the state the re-admission drain selects.
			await inner.MarkFailedAsync(SharedMessageId, HandlerTypeName, "seeded", CancellationToken.None)
				.ConfigureAwait(false);
			var seeded = await inner.GetEntryAsync(SharedMessageId, HandlerTypeName, CancellationToken.None)
					.ConfigureAwait(false)
				?? throw new InvalidOperationException("Seeded inbox entry was not stored under its own key.");
			seeded.LastAttemptAt = DateTimeOffset.UtcNow.AddHours(-1);
			seeded.TenantId = entryTenantId;

			// The record the drain will meet. Composed the same way production composes it, so this arm
			// cannot drift from the implementation through an escaping change.
			var dedup = new RecordingDeduplicationStore();
			await dedup.AddAsync(
					SegmentedKey.Compose(seedIdentityForTenant, SharedMessageId, HandlerTypeName),
					null, CancellationToken.None)
				.ConfigureAwait(false);

			var processor = new InboxProcessor(
				CreateOptions(), inner, MeteredServiceProvider.With(provider), new DispatchJsonSerializer(),
				NullLogger<InboxProcessor>.Instance,
				deduplicationStore: dedup,
				circuitBreakerRegistry: PassThroughCircuitBreakerRegistry.Instance,
				deadLetterQueue: Excalibur.Dispatch.ErrorHandling.NullDeadLetterQueue.Instance);

			processor.Init("dispatcher-cross-tenant-dedup");

			harnessRef.Processor = processor;
			return harnessRef;
		}

		private InboxProcessor Processor { get; set; } = processor;

		public async Task DrainAsync() =>
			_ = await Processor.DispatchPendingMessagesAsync(CancellationToken.None).ConfigureAwait(false);

		public ValueTask DisposeAsync() => provider.DisposeAsync();

		private static IOptions<DeliveryInboxOptions> CreateOptions() =>
			Options.Create(new DeliveryInboxOptions());
	}

	/// <summary>A deduplication store that actually stores keys, so a wrong key cannot match by accident.</summary>
	private sealed class RecordingDeduplicationStore : IDeduplicationStore
	{
		private readonly ConcurrentDictionary<string, byte> _keys = new(StringComparer.Ordinal);

		public Task<bool> ContainsAsync(string messageId, CancellationToken cancellationToken) =>
			Task.FromResult(_keys.ContainsKey(messageId));

		public Task AddAsync(string messageId, TimeSpan? expiry, CancellationToken cancellationToken)
		{
			_ = _keys.TryAdd(messageId, 0);
			return Task.CompletedTask;
		}

		public Task<bool> RemoveAsync(string messageId, CancellationToken cancellationToken) =>
			Task.FromResult(_keys.TryRemove(messageId, out _));

		public Task<int> ClearExpiredAsync(CancellationToken cancellationToken) => Task.FromResult(0);

		public Task<DeduplicationResult> CheckAndMarkAsync(
			string messageId, DeduplicationContext context, CancellationToken cancellationToken) =>
			throw new NotSupportedException(
				"The inbox drain deliberately does not use CheckAndMarkAsync: it marks at check time, so a "
				+ "handler that then faults would leave a durable record asserting the message was handled "
				+ "while the entry is re-admitted. This throw exists so a future change to that path fails "
				+ "loudly here rather than silently losing a message.");
	}
}
