// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Outbox.Marten;

using global::Marten;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using Shouldly;

using Xunit;

namespace Excalibur.Integration.Tests.Data.Outbox;

/// <summary>
/// Real-PostgreSQL lock: <see cref="MartenOutboxStore"/> offers claim-scoped dead-lettering, so
/// <c>OutboxProcessor</c> accepts it, and a dead-lettered message is never claimed again.
/// </summary>
[Collection(PostgresOutboxStoreTestCollection.CollectionName)]
[Trait("Category", "Integration")]
[Trait("Component", "Data")]
[Trait("Database", "Postgres")]
public sealed class MartenOutboxClaimScopedDeadLetterShould
{
	private static IDocumentStore? sharedDocumentStore;

	private readonly PostgresOutboxStoreContainerFixture _fixture;

	public MartenOutboxClaimScopedDeadLetterShould(PostgresOutboxStoreContainerFixture fixture) => _fixture = fixture;

	private MartenOutboxStore NewStore(TimeSpan? claimTimeout = null)
	{
		var documentStore = sharedDocumentStore ??= DocumentStore.For(opts =>
		{
			opts.Connection(_fixture.ConnectionString);
			opts.AutoCreateSchemaObjects = global::JasperFx.AutoCreate.All;
			opts.DatabaseSchemaName = "marten_outbox_dlq";
		});

		return new MartenOutboxStore(
			documentStore,
			Options.Create(new MartenOutboxStoreOptions
			{
				ClaimTimeout = claimTimeout ?? TimeSpan.FromMinutes(5),
				ClaimsSchemaName = "marten_outbox_dlq",
				ClaimsTableName = "excalibur_outbox_claims_dlq",
				FailureBackoffFloorSeconds = 1,
			}),
			NullLogger<MartenOutboxStore>.Instance);
	}

	[Fact]
	public void OfferTheCapabilityTheProcessorProbesFor()
	{
		_fixture.DockerAvailable.ShouldBeTrue("never skipped");

		// OutboxProcessor's startup check probes exactly this, through GetService, on an unfenced host.
		_ = DeadLetterable(NewStore());
	}

	[Fact]
	public async Task NeverClaimAMessageAgainOnceItsHolderDeadLettersIt()
	{
		_fixture.DockerAvailable.ShouldBeTrue("never skipped");

		var store = NewStore(TimeSpan.FromSeconds(2));
		var (message, claim) = await StageAndClaimAsync(store).ConfigureAwait(false);
		var deadLetterable = DeadLetterable(store);

		(await deadLetterable.MarkDeadLetteredAsync(message.Id, "poison", 3, claim, CancellationToken.None).ConfigureAwait(false))
			.ShouldBe(OutboxCompletionOutcome.Applied);

		// Past the lease and the floor, a released or failed message would be claimable again; a dead-lettered one is not.
		await Task.Delay(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
		(await NewStore(TimeSpan.FromSeconds(2)).GetUnsentMessagesAsync(50, CancellationToken.None).ConfigureAwait(false))
			.Select(m => m.Id).ShouldNotContain(message.Id);

		(await deadLetterable.MarkDeadLetteredAsync(message.Id, "again", 4, claim, CancellationToken.None).ConfigureAwait(false))
			.ShouldBe(OutboxCompletionOutcome.AlreadyTerminal, "a terminal message is never dead-lettered twice");
	}

	[Fact]
	public async Task RefuseADeadLetterFromAnotherAcquisitionAndLeaveTheMessageDeliverable()
	{
		_fixture.DockerAvailable.ShouldBeTrue("never skipped");

		var store = NewStore();
		var (message, claim) = await StageAndClaimAsync(store).ConfigureAwait(false);

		(await DeadLetterable(store).MarkDeadLetteredAsync(message.Id, "poison", 1, claim + "-other", CancellationToken.None).ConfigureAwait(false))
			.ShouldBe(OutboxCompletionOutcome.ClaimLost);

		// Liveness: the real holder can still complete it.
		(await store.MarkSentAsync(message.Id, claim, CancellationToken.None).ConfigureAwait(false))
			.ShouldBe(OutboxCompletionOutcome.Applied);
	}

	private static IClaimScopedDeadLetterableOutboxStore DeadLetterable(MartenOutboxStore store)
	{
		var capability = ((IOutboxStore)store).GetService(typeof(IClaimScopedDeadLetterableOutboxStore));
		capability.ShouldNotBeNull("the Marten store must offer claim-scoped dead-lettering");
		return (IClaimScopedDeadLetterableOutboxStore)capability;
	}

	private static async Task<(OutboundMessage Message, string Claim)> StageAndClaimAsync(MartenOutboxStore store)
	{
		var message = new OutboundMessage("test.message", [5], "dest");
		await store.StageMessageAsync(message, CancellationToken.None).ConfigureAwait(false);
		var claimed = (await store.GetUnsentMessagesAsync(50, CancellationToken.None).ConfigureAwait(false))
			.Single(m => m.Id == message.Id);
		return (message, claimed.DispatcherId!);
	}
}
