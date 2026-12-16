// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Middleware.Inbox;
using Excalibur.Dispatch.Options.Configuration;
using Excalibur.Dispatch.Serialization;
using Excalibur.Inbox.InMemory;

using FakeItEasy;

using Microsoft.Extensions.Logging.Abstractions;

using Shouldly;

using Xunit;

namespace Excalibur.Dispatch.Tests.Middleware.Inbox;

/// <summary>
/// A delivery is acknowledged to the transport only if its inbox entry is Processed. A redelivery that
/// arrives while another processor still holds the entry must come back as a NON-success, so the obvious
/// consumer mapping (<c>Succeeded</c> to acknowledge, otherwise requeue) keeps the message on the broker.
/// Reporting success there lets the transport delete a message no handler has completed.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
public sealed class InboxInFlightDuplicateShould
{
	private const string MessageId = "in-flight-msg";
	private static readonly TimeSpan Lease = TimeSpan.FromMinutes(5);

	[Fact]
	public async Task ReturnNonSuccess_WhenAnotherProcessorHoldsTheLease()
	{
		using var store = CreateStore();
		var middleware = CreateMiddleware(store);
		// The SAME derivation the middleware uses (InboxMiddleware.cs:699), not a copy of the formula.
		// GetDeduplicationName falls back to "{FullName}, {AssemblyName}" when a type declares no
		// [MessageName], and TestMessage declares none -- so a bare FullName seeds the store under a
		// DIFFERENT key, the middleware finds no held entry, and it runs the handler. That is exactly how
		// both arms in this class were failing: they asserted correct suppression against a store the
		// middleware was never looking at.
		var handlerType = MessageNameHelper.GetDeduplicationName(typeof(TestMessage));

		// Processor 1 holds a live lease and is still running its handler.
		var heldByP1 = await store.TryAcquireLeaseAsync(MessageId, handlerType, Lease, CancellationToken.None);
		heldByP1.ShouldNotBeNull();

		// Processor 2 receives the redelivery.
		var invoked = false;
		var result = await middleware.InvokeAsync(new TestMessage(), CreateContext(), Next(() => invoked = true), CancellationToken.None);

		invoked.ShouldBeFalse("the entry is held elsewhere, so this delivery must not run the handler");
		result.Succeeded.ShouldBeFalse("an in-flight entry is not a handled one; success lets the transport delete an unfinished message");
		result.Disposition.ShouldBe(MessageDisposition.InFlightElsewhere);
	}

	[Fact]
	public async Task SuppressAsSuccess_OnlyOnceTheEntryIsProcessed()
	{
		using var store = CreateStore();
		var middleware = CreateMiddleware(store);
		// The SAME derivation the middleware uses (InboxMiddleware.cs:699), not a copy of the formula.
		// GetDeduplicationName falls back to "{FullName}, {AssemblyName}" when a type declares no
		// [MessageName], and TestMessage declares none -- so a bare FullName seeds the store under a
		// DIFFERENT key, the middleware finds no held entry, and it runs the handler. That is exactly how
		// both arms in this class were failing: they asserted correct suppression against a store the
		// middleware was never looking at.
		var handlerType = MessageNameHelper.GetDeduplicationName(typeof(TestMessage));

		var heldByP1 = await store.TryAcquireLeaseAsync(MessageId, handlerType, Lease, CancellationToken.None);
		(await store.CompleteAsync(MessageId, handlerType, heldByP1!.Value, CancellationToken.None)).ShouldBeTrue();

		var invoked = false;
		var result = await middleware.InvokeAsync(new TestMessage(), CreateContext(), Next(() => invoked = true), CancellationToken.None);

		invoked.ShouldBeFalse();
		result.Succeeded.ShouldBeTrue("a Processed entry is a settled duplicate and is acknowledged");
		result.Disposition.ShouldBe(MessageDisposition.SuppressedAsDuplicate);
	}

	[Fact]
	public async Task RunTheHandler_WhenNoProcessorHoldsTheEntry()
	{
		using var store = CreateStore();
		var middleware = CreateMiddleware(store);

		var invoked = false;
		var result = await middleware.InvokeAsync(new TestMessage(), CreateContext(), Next(() => invoked = true), CancellationToken.None);

		invoked.ShouldBeTrue();
		result.Succeeded.ShouldBeTrue();
	}

	[Fact]
	public async Task ReturnNonSuccess_InLightMode_WhenAnEarlierDeliveryIsStillRunning()
	{
		using var deduplicator = CreateDeduplicator();
		var middleware = CreateLightMiddleware(deduplicator);

		// Delivery 1 is admitted and is still inside its handler.
		var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var first = middleware.InvokeAsync(new TestMessage(), CreateContext(), async (_, _, _) =>
		{
			entered.SetResult();
			await release.Task;
			return MessageResult.Success();
		}, CancellationToken.None).AsTask();
		await entered.Task;

		// The broker redelivers to the same process while delivery 1 runs.
		var invoked = false;
		var second = await middleware.InvokeAsync(new TestMessage(), CreateContext(), Next(() => invoked = true), CancellationToken.None);

		invoked.ShouldBeFalse();
		second.Succeeded.ShouldBeFalse("delivery 1 has not completed; success lets the transport delete a message nothing has finished");
		second.Disposition.ShouldBe(MessageDisposition.InFlightElsewhere);

		release.SetResult();
		(await first).Succeeded.ShouldBeTrue();
	}

	[Fact]
	public async Task KeepTheMessageRedeliverable_InLightMode_WhenTheEarlierDeliveryFailsAfterARefusal()
	{
		using var deduplicator = CreateDeduplicator();
		var middleware = CreateLightMiddleware(deduplicator);

		// d1 claims and is still running.
		var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var first = middleware.InvokeAsync(new TestMessage(), CreateContext(), async (_, _, _) =>
		{
			entered.SetResult();
			await release.Task;
			throw new InvalidOperationException("d1 fails after d2 was refused");
		}, CancellationToken.None).AsTask();
		await entered.Task;

		// d2 is refused while d1 runs: it must NOT be acknowledged.
		var second = await middleware.InvokeAsync(new TestMessage(), CreateContext(), Next(() => { }), CancellationToken.None);
		second.Succeeded.ShouldBeFalse("d1 may still fail; acknowledging d2 would lose the message");

		// d1 throws and releases.
		release.SetResult();
		_ = await Should.ThrowAsync<InvalidOperationException>(first);

		// The broker redelivers d2 (it was not acknowledged) and the handler now runs.
		var invoked = false;
		var third = await middleware.InvokeAsync(new TestMessage(), CreateContext(), Next(() => invoked = true), CancellationToken.None);
		invoked.ShouldBeTrue("the message must still be processable after d1 failed");
		third.Succeeded.ShouldBeTrue();
	}

	[Fact]
	public async Task SuppressAsSuccess_InLightMode_OnceTheEarlierDeliveryCompleted()
	{
		using var deduplicator = CreateDeduplicator();
		var middleware = CreateLightMiddleware(deduplicator);

		(await middleware.InvokeAsync(new TestMessage(), CreateContext(), Next(() => { }), CancellationToken.None)).Succeeded.ShouldBeTrue();

		var invoked = false;
		var result = await middleware.InvokeAsync(new TestMessage(), CreateContext(), Next(() => invoked = true), CancellationToken.None);

		invoked.ShouldBeFalse();
		result.Succeeded.ShouldBeTrue("a completed delivery is a settled duplicate and is acknowledged");
		result.Disposition.ShouldBe(MessageDisposition.SuppressedAsDuplicate);
	}

	[Fact]
	public async Task RunTheHandlerAgain_InLightMode_AfterTheEarlierDeliveryFailed()
	{
		using var deduplicator = CreateDeduplicator();
		var middleware = CreateLightMiddleware(deduplicator);

		(await middleware.InvokeAsync(new TestMessage(), CreateContext(),
			(_, _, _) => new ValueTask<IMessageResult>(MessageResult.Failed("boom")), CancellationToken.None)).Succeeded.ShouldBeFalse();

		var invoked = false;
		var result = await middleware.InvokeAsync(new TestMessage(), CreateContext(), Next(() => invoked = true), CancellationToken.None);

		invoked.ShouldBeTrue();
		result.Succeeded.ShouldBeTrue();
	}

	[Fact]
	public async Task RecordACompletionWhoeverFinishes_AndNeverReleaseIt()
	{
		using var deduplicator = CreateDeduplicator();
		var held = await deduplicator.TryClaimAsync("id", Lease, CancellationToken.None);
		held.ShouldNotBeNull();

		// A delivery whose claim was taken over still records its completion: its effects happened.
		(await deduplicator.CompleteAsync("id", new LeaseToken("someone-else"), CancellationToken.None)).ShouldBeTrue();
		(await deduplicator.IsCompletedAsync("id", CancellationToken.None)).ShouldBeTrue();

		// The live holder's later release cannot erase it.
		(await deduplicator.ReleaseAsync("id", held.Value, CancellationToken.None)).ShouldBeFalse();
		(await deduplicator.IsCompletedAsync("id", CancellationToken.None)).ShouldBeTrue();
	}

	private static Excalibur.Dispatch.Delivery.InMemoryDeduplicator CreateDeduplicator() =>
		new Excalibur.Dispatch.Delivery.InMemoryDeduplicator(Microsoft.Extensions.Options.Options.Create(new Excalibur.Dispatch.Options.Delivery.InMemoryDeduplicatorOptions { EnableAutomaticCleanup = false }), new global::Tests.Shared.Helpers.TestMeterFactory(), null,
			NullLogger<Excalibur.Dispatch.Delivery.InMemoryDeduplicator>.Instance);

	private static InboxMiddleware CreateLightMiddleware(IInMemoryDeduplicator deduplicator) =>
		new(Microsoft.Extensions.Options.Options.Create(new InboxConfigurationOptions { Enabled = true, ProcessingTimeout = Lease }),
			inboxStore: null,
			deduplicator,
			NullLogger<InboxMiddleware>.Instance,
			// Untenanted mode: RequireTenant defaults false, so the dedup key carries the untenanted
			// sentinel exactly as a null context produced before this became a required parameter.
			Excalibur.Dispatch.UntenantedContext.Instance,
			Microsoft.Extensions.Options.Options.Create(new Excalibur.Dispatch.TenantContextOptions()));

	private static InMemoryInboxStore CreateStore() =>
		new(Microsoft.Extensions.Options.Options.Create(new InMemoryInboxOptions()),
			NullLogger<InMemoryInboxStore>.Instance,
			UntenantedContext.Instance);

	private static InboxMiddleware CreateMiddleware(IInboxStore store) =>
		new(Microsoft.Extensions.Options.Options.Create(new InboxConfigurationOptions { Enabled = true, ProcessingTimeout = Lease }),
			store,
			deduplicator: null,
			NullLogger<InboxMiddleware>.Instance,
			// Untenanted mode: RequireTenant defaults false, so the dedup key carries the untenanted
			// sentinel exactly as a null context produced before this became a required parameter.
			Excalibur.Dispatch.UntenantedContext.Instance,
			Microsoft.Extensions.Options.Options.Create(new Excalibur.Dispatch.TenantContextOptions()));

	private static DispatchRequestDelegate Next(Action onInvoke) => (_, _, _) =>
	{
		onInvoke();
		return new ValueTask<IMessageResult>(MessageResult.Success());
	};

	private static IMessageContext CreateContext()
	{
		var context = A.Fake<IMessageContext>();
		_ = A.CallTo(() => context.Items).Returns(new Dictionary<string, object>(StringComparer.Ordinal));
		_ = A.CallTo(() => context.Features).Returns(new Dictionary<Type, object>());
		// The identifier is deliberate setup, so the fixture must also say it was SUPPLIED rather than
		// minted. A context that states no provenance offers no deduplication identity, which would make
		// the message unkeyable and bypass the inbox entirely -- these arms would then assert nothing.
		_ = A.CallTo(() => context.MessageId).Returns(MessageId);
		_ = A.CallTo(() => context.MessageIdWasAssigned).Returns(true);
		return context;
	}

	private sealed class TestMessage : IDispatchMessage;
}
