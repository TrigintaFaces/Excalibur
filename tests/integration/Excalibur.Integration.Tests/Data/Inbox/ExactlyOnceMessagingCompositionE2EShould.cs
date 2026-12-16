// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;

using Excalibur.Inbox.SqlServer;
using Excalibur.Outbox.SqlServer;

using Microsoft.Extensions.DependencyInjection;

using Shouldly;

#pragma warning disable CA1812 // Instantiated by xUnit.

namespace Excalibur.Integration.Tests.Data.Inbox;

/// <summary>
/// qpvcu8 (S872, 02sj2h E2) — end-to-end exactly-once conformance for the turnkey
/// <c>AddExactlyOnceMessaging</c> composition (qzp9k7) under fault injection (duplicate submit + consumer
/// crash mid-flight + redelivery), against a live SQL Server container.
/// </summary>
/// <remarks>
/// <para>
/// <c>AddExactlyOnceMessaging&lt;TOutboxStore, TInboxStore&gt;</c> is a COMPOSITION of the shipped
/// <c>AddOutbox</c> + <c>AddInbox</c> registrations plus the dedup window — not a new primitive. This lock
/// resolves the inbox THROUGH the composed registration (not a hand-constructed store) and proves the wired
/// component actually delivers exactly-once: a crashed consumer redelivers, and the committed handler effect
/// is applied exactly once across the duplicate + redelivery.
/// </para>
/// <para>
/// NEVER SKIPPED — Docker unavailability fails the fixture fast. NON-VACUOUS: RED against the pre-seam
/// baseline because <see cref="SqlServerInboxStore"/> does not yet implement
/// <see cref="ITransactionalInboxStore"/>, so the composition cannot yet resolve a transactional inbox
/// (the exactly-once guarantee boundary). Also RED against a composition that resolves a non-transactional
/// inbox, or an impl that double-applies the effect on redelivery.
/// </para>
/// </remarks>
[Collection(SqlServerInboxStoreTestCollection.CollectionName)]
[Trait("Category", "Integration")]
[Trait("Component", "Core")]
[Trait("Database", "SqlServer")]
public sealed class ExactlyOnceMessagingCompositionE2EShould : IAsyncLifetime
{
	/// <summary>
	/// Dedicated database holding the SINGLE-TENANT inbox schema for this composition.
	/// </summary>
	/// <remarks>
	/// The shared fixture's table is deliberately MULTI-TENANT (PK <c>(MessageId, HandlerType, TenantId)</c>
	/// with <c>TenantId NOT NULL</c>) because the tenant-isolation locks need that shape. This E2E composes
	/// the TURNKEY DEFAULT — <c>AddExactlyOnceMessaging</c> with no <c>AddMultiTenancy</c> — which resolves a
	/// single-tenant store, so <c>InboxSchemaContract.Verify</c> correctly fail-fasts against the shared
	/// table. Registering multi-tenancy to satisfy it would change WHAT IS UNDER TEST (the default
	/// composition IS the subject). Both shapes ship under the same table name, so they are separated by
	/// database rather than by renaming the table in a copied script.
	/// </remarks>
	private const string SingleTenantDatabaseName = "inbox_exactlyonce_e2e";

	private readonly SqlServerInboxStoreContainerFixture _fixture;
	private string _inboxConnectionString = string.Empty;

	/// <summary>
	/// Initializes a new instance of the <see cref="ExactlyOnceMessagingCompositionE2EShould"/> class.
	/// </summary>
	/// <param name="fixture">The shared SQL Server inbox container fixture.</param>
	public ExactlyOnceMessagingCompositionE2EShould(SqlServerInboxStoreContainerFixture fixture)
	{
		_fixture = fixture;
	}

	/// <inheritdoc/>
	public async ValueTask InitializeAsync()
	{
		_fixture.DockerAvailable.ShouldBeTrue(
			"SQL Server container must be available - real-infra E2E exactly-once lock is never skipped.");

		await _fixture.EnsureInitializedAsync().ConfigureAwait(false);

		_inboxConnectionString = await ShippedInboxSchema.EnsureDatabaseAndSchemaAsync(
			_fixture.ConnectionString, SingleTenantDatabaseName, CancellationToken.None).ConfigureAwait(false);
		await ShippedInboxSchema.ResetAsync(_inboxConnectionString, CancellationToken.None).ConfigureAwait(false);
	}

	/// <inheritdoc/>
	public async ValueTask DisposeAsync()
	{
		if (_inboxConnectionString.Length > 0)
		{
			await ShippedInboxSchema.ResetAsync(_inboxConnectionString, CancellationToken.None).ConfigureAwait(false);
		}
	}

	[Fact]
	public async Task ExactlyOnceComposition_UnderDuplicateSubmitAndConsumerCrash_AppliesEffectExactlyOnce()
	{
		await using var provider = BuildComposedProvider();

		// What a host runs before it starts anything: every start-up guard the composition registers, including
		// the transactional guarantee-boundary check, must accept the SQL Server stores.
		provider.GetRequiredService<Microsoft.Extensions.Options.IStartupValidator>().Validate();

		// The outbox half of the composition must be a store the container can actually produce.
		_ = provider.GetRequiredKeyedService<IOutboxStore>("default").ShouldBeOfType<SqlServerOutboxStore>();

		// Resolve the inbox THROUGH the composed registration (keyed "default", the seam AddInbox wires).
		var inbox = provider.GetRequiredKeyedService<IInboxStore>("default");

		// The composed registration must resolve a TRANSACTIONAL inbox to honor the exactly-once boundary —
		// RED until SqlServerInboxStore implements ITransactionalInboxStore.
		var transactional = inbox as ITransactionalInboxStore;
		_ = transactional.ShouldNotBeNull(
			"AddExactlyOnceMessaging must compose a transactional inbox (ITransactionalInboxStore) so its " +
			"documented exactly-once guarantee boundary holds end-to-end.");

		// A single logical message submitted (and duplicated) into the pipeline.
		var messageId = Guid.NewGuid().ToString();
		const string handlerType = "Handler.Type.E2E";
		var committedEffects = 0;

		// Fault 1 — consumer crash mid-flight on first delivery: the transaction rolls back, nothing marked.
		// Tolerate either failure signal (rethrow or return) and assert the durable rolled-back outcome.
		try
		{
			_ = await transactional.TryProcessTransactionallyAsync(
				messageId,
				handlerType,
				(_, _) => throw new InvalidOperationException("simulated consumer crash mid-flight"),
				CancellationToken.None).ConfigureAwait(false);
		}
		catch (InvalidOperationException)
		{
			// Expected if the impl propagates the handler failure to the caller.
		}

		(await inbox.IsProcessedAsync(messageId, handlerType, CancellationToken.None).ConfigureAwait(false))
			.ShouldBeFalse("a crashed consumer must leave the message unprocessed and redeliverable");

		// Redelivery — handler succeeds and its effect commits atomically with the processed-mark.
		var first = await transactional.TryProcessTransactionallyAsync(
			messageId,
			handlerType,
			(_, _) =>
			{
				Interlocked.Increment(ref committedEffects);
				return ValueTask.CompletedTask;
			},
			CancellationToken.None).ConfigureAwait(false);
		first.ShouldBeTrue("the redelivered message is processed successfully exactly once");

		// Fault 2 — DUPLICATE submit of the same message: the handler effect must NOT be re-applied.
		var duplicate = await transactional.TryProcessTransactionallyAsync(
			messageId,
			handlerType,
			(_, _) =>
			{
				Interlocked.Increment(ref committedEffects);
				return ValueTask.CompletedTask;
			},
			CancellationToken.None).ConfigureAwait(false);
		duplicate.ShouldBeFalse("a duplicate submit of an already-processed message is suppressed");

		// End-to-end exactly-once: exactly ONE committed handler effect despite crash + redelivery + duplicate.
		committedEffects.ShouldBe(1,
			"the handler effect must be applied exactly once end-to-end under duplicate submit and consumer crash");
	}

	/// <summary>
	/// END TO END, through the composed pipeline: a message is dispatched and handled, the process is replaced
	/// (a new container, so nothing held in memory survives; the same SQL Server inbox), and the same message is
	/// delivered again. The handler does not run a second time and the redelivery is reported as a suppressed
	/// duplicate. RED input: the inbox middleware not given the durable store start-up validated, so that it
	/// deduplicates in process memory and forgets the message with the process.
	/// </summary>
	[Fact]
	public async Task RedeliveryAfterAProcessRestart_ThroughTheComposedPipeline_DoesNotRunTheHandlerAgain()
	{
		var counter = new RestartSurvivingCounter();
		var messageId = $"e2e-{Guid.NewGuid():N}";
		var dispositions = new List<string>();

		for (var process = 0; process < 2; process++)
		{
			await using var provider = BuildComposedProvider(services =>
			{
				_ = services.AddSingleton(counter);
				_ = services.AddActionHandler<RecordPayment, RecordPaymentHandler>(ServiceLifetime.Scoped);
			});
			provider.GetRequiredService<Microsoft.Extensions.Options.IStartupValidator>().Validate();

			await using var scope = provider.CreateAsyncScope();
			var message = new RecordPayment("p-1");
			var context = new Excalibur.Dispatch.Messaging.MessageContext(message, scope.ServiceProvider) { MessageId = messageId };
			var result = await scope.ServiceProvider.GetRequiredService<IDispatcher>()
				.DispatchAsync(message, context, CancellationToken.None).ConfigureAwait(false);
			dispositions.Add($"{(result.Succeeded ? "ok" : "failed:" + result.ErrorMessage)}/{result.Disposition}");
		}

		$"{counter.Handled} [{string.Join(", ", dispositions)}]".ShouldBe("1 [ok/Handled, ok/SuppressedAsDuplicate]");
	}

	private sealed class RestartSurvivingCounter
	{
		private int _handled;

		public int Handled => Volatile.Read(ref _handled);

		public void Record() => Interlocked.Increment(ref _handled);
	}

	private sealed record RecordPayment(string PaymentId) : IDispatchAction;

	private sealed class RecordPaymentHandler(RestartSurvivingCounter counter) : IActionHandler<RecordPayment>
	{
		public ValueTask HandleAsync(RecordPayment action, IMessageContext context, CancellationToken cancellationToken)
		{
			counter.Record();
			return ValueTask.CompletedTask;
		}
	}

	private ServiceProvider BuildComposedProvider(Action<IServiceCollection>? configure = null)
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		configure?.Invoke(services);

		// The supported composition: each store is registered by its provider, and the turnkey call composes
		// exactly-once over whatever is registered. The SQL Server outbox store has no public constructor, so
		// it cannot be handed to the container as a type argument.
		_ = services.AddSqlServerOutboxStore(options =>
			options.ConnectionString = _fixture.ConnectionString);
		_ = services.AddSqlServerInboxStore(options =>
		{
			// The dedicated single-tenant database; schema/table are the shipped script's own names.
			options.ConnectionString = _inboxConnectionString;
			options.SchemaName = "dbo";
			options.TableName = "inbox_messages";
		});

		// The inbox middleware is what asks the store for the transactional path; requiring the guarantee
		// without it in the pipeline is refused at start-up.
		_ = services.AddDispatch(static dispatch => _ = dispatch.UseInbox());

		_ = services.AddExactlyOnceMessaging(options =>
			options.RequireTransactionalExactlyOnce = true);

		return services.BuildServiceProvider();
	}
}
