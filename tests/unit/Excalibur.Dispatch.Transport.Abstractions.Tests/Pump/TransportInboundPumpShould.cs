// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;

using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Delivery.Handlers;
using Excalibur.Dispatch.Delivery.Registry;
using Excalibur.Dispatch.Features;
using Excalibur.Dispatch.Serialization;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;

namespace Excalibur.Dispatch.Transport.Abstractions.Tests.Pump;

/// <summary>
/// The inbound pump, resolved through <c>AddTransportInboundPump</c> from a real container with the real
/// dispatcher, carries a received message to its handler and settles it by the rules in the transport
/// settlement guarantee.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Transport")]
public sealed partial class TransportInboundPumpShould
{
	private const string Transport = "orders";

	/// <summary>
	/// SAFETY. An event received from a transport that no handler is registered for is dead-lettered, never
	/// acknowledged: an acknowledgement tells the broker the message was handled, and nothing downstream can
	/// learn it was not. RED input: a publish with no subscriber reported as success on the receive path.
	/// </summary>
	[Fact]
	public async Task Dead_letter_a_received_event_that_no_handler_is_registered_for()
	{
		MessageTypeRegistry.RegisterType<OrderNoted>();
		await using var host = await PumpHost.StartAsync();
		host.Receiver.Enqueue(host.Message(new OrderNoted("o-20"), id: "m-20"));

		await host.Receiver.WaitForSettlementAsync("m-20");

		host.Receiver.Outcome("m-20").ShouldBe("dead-letter");
		host.Receiver.Reason("m-20").ShouldNotBeNull().ShouldContain("no handler");
		host.Handled.ShouldBeEmpty();
	}

	/// <summary>LIVENESS for the arm above: the same event with a handler registered is handled and acknowledged.</summary>
	[Fact]
	public async Task Acknowledge_a_received_event_that_a_handler_is_registered_for()
	{
		MessageTypeRegistry.RegisterType<OrderNoted>();
		PrecompiledDirectDispatchRegistry.RegisterEventHandler<OrderNoted, OrderNotedHandler>();
		await using var host = await PumpHost.StartAsync(
			configure: static s => _ = s.AddScoped<IEventHandler<OrderNoted>, OrderNotedHandler>());
		host.Receiver.Enqueue(host.Message(new OrderNoted("o-21"), id: "m-21"));

		await host.Receiver.WaitForSettlementAsync("m-21");

		host.Receiver.Outcome("m-21").ShouldBe("ack", host.Receiver.Reason("m-21"));
		host.Handled.ShouldBe(["o-21"]);
	}

	/// <summary>
	/// An endpoint that declares it receives types it does not handle acknowledges such a message instead of
	/// dead-lettering it. RED input: the declaration ignored.
	/// </summary>
	[Fact]
	public async Task Acknowledge_a_received_event_with_no_handler_when_the_endpoint_declares_it_expects_them()
	{
		MessageTypeRegistry.RegisterType<OrderNoted>();
		await using var host = await PumpHost.StartAsync(acknowledgeUnhandled: true);
		host.Receiver.Enqueue(host.Message(new OrderNoted("o-22"), id: "m-22"));

		await host.Receiver.WaitForSettlementAsync("m-22");

		host.Receiver.Outcome("m-22").ShouldBe("ack");
		host.Handled.ShouldBeEmpty();
	}

	/// <summary>
	/// SAFETY, through a pipeline with the inbox seated. The unhandled event is dead-lettered, and it is not
	/// recorded as processed: a redelivery of the same message is dead-lettered for the same reason rather
	/// than suppressed as a duplicate of a run that never happened. RED input: the no-handler publish reported
	/// as success, which the inbox then finalises.
	/// </summary>
	[Fact]
	public async Task Dead_letter_a_received_event_with_no_handler_through_the_inbox_without_recording_it_as_processed()
	{
		MessageTypeRegistry.RegisterType<OrderNoted>();
		await using var host = await PumpHost.StartAsync(configure: static s => _ = s.AddDispatch(static d => _ = d.UseInbox()));
		host.Receiver.Enqueue(host.Message(new OrderNoted("o-23"), id: "m-23"));
		await host.Receiver.WaitForSettlementAsync("m-23");
		host.Receiver.Enqueue(host.Message(new OrderNoted("o-23"), id: "m-23"));
		await host.Receiver.WaitForSettlementAsync("m-23", count: 2);

		host.Receiver.Outcome("m-23").ShouldBe("dead-letter");
		host.Receiver.Reason("m-23").ShouldNotBeNull().ShouldContain("no handler");
		host.Handled.ShouldBeEmpty();
	}

	/// <summary>
	/// CONTROL for the arm above: the same host deduplicates a handled event, so the inbox is seated in it and
	/// the arm above is not passing because nothing would have recorded the message anyway.
	/// </summary>
	[Fact]
	public async Task Run_the_handler_once_for_a_redelivered_event_through_the_inbox()
	{
		MessageTypeRegistry.RegisterType<OrderNoted>();
		await using var host = await PumpHost.StartAsync(configure: static s =>
		{
			PrecompiledDirectDispatchRegistry.RegisterEventHandler<OrderNoted, OrderNotedHandler>();
			_ = s.AddScoped<IEventHandler<OrderNoted>, OrderNotedHandler>();
			_ = s.AddDispatch(static d => _ = d.UseInbox());
		});
		host.Receiver.Enqueue(host.Message(new OrderNoted("o-24"), id: "m-24"));
		await host.Receiver.WaitForSettlementAsync("m-24");
		host.Receiver.Enqueue(host.Message(new OrderNoted("o-24"), id: "m-24"));
		await host.Receiver.WaitForSettlementAsync("m-24", count: 2);

		host.Receiver.Outcome("m-24").ShouldBe("ack");
		host.Handled.ShouldBe(["o-24"]);
	}

	/// <summary>
	/// SAFETY. A command received from a transport that no handler is registered for is dead-lettered on its
	/// first delivery: redelivering it to the same process changes nothing, so retrying it to the attempt limit
	/// only holds the queue. RED input: the missing handler treated as an ordinary handler failure.
	/// </summary>
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task Dead_letter_a_received_command_that_no_handler_is_registered_for_on_its_first_delivery(bool throughTheInbox)
	{
		MessageTypeRegistry.RegisterType<CancelOrder>();
		await using var host = await PumpHost.StartAsync(maxAttempts: 5, configure: s =>
		{
			if (throughTheInbox)
			{
				_ = s.AddDispatch(static d => _ = d.UseInbox());
			}
		});
		var message = host.Message(new CancelOrder("o-30"), id: "m-30");
		message.DeliveryCount = 1;
		host.Receiver.Enqueue(message);
		for (var i = 0; i < 100 && host.Receiver.Outcome("m-30") is null; i++)
		{
			await Task.Delay(20);
			host.Clock.Advance(TimeSpan.FromSeconds(1));
		}

		host.Receiver.Outcome("m-30").ShouldBe("dead-letter", host.Receiver.Reason("m-30"));
		host.Receiver.Reason("m-30").ShouldNotBeNull().ShouldContain("no handler");
	}

	[Fact]
	public async Task Invoke_the_handler_and_acknowledge_the_message()
	{
		await using var host = await PumpHost.StartAsync();
		host.Receiver.Enqueue(host.Message(new PlaceOrder("o-1"), id: "m-1"));

		await host.Receiver.WaitForSettlementAsync("m-1");

		host.Handled.ShouldBe(["o-1"]);
		host.Receiver.Outcome("m-1").ShouldBe("ack");
	}

	[Fact]
	public async Task Refuse_to_start_when_the_transport_has_no_dead_letter_destination()
	{
		var error = await Should.ThrowAsync<InvalidOperationException>(() => PumpHost.StartAsync(hasDeadLetter: false));

		error.Message.ShouldContain("dead-letter");
	}

	[Fact]
	public async Task Refuse_to_start_when_the_transport_counts_no_deliveries_and_no_inbox_store_keeps_a_count()
	{
		var error = await Should.ThrowAsync<InvalidOperationException>(() => PumpHost.StartAsync(reportsDeliveryCount: false));

		error.Message.ShouldContain("inbox store");
	}

	[Fact]
	public async Task Dead_letter_at_the_limit_counted_by_the_inbox_store_when_the_broker_counts_nothing()
	{
		// The inbox has already recorded one failed attempt, from a previous process or consumer. The pump's
		// own count would be 1 on this delivery and requeue it; the durable count says this is attempt 2.
		var store = A.Fake<IInboxStore>();
		// Keyed through the SHARED deduplication-name definition, not the type's full name. The pump's probe
		// derived that name locally and the inbox had moved on, so the lookup missed every entry and the
		// durable count silently fell back to the pump's own -- which is this arm's whole subject. Stubbing
		// the shared function is what keeps the test and the reader from drifting apart again.
		A.CallTo(() => store.GetEntryAsync(
				"m-10",
				MessageNameHelper.GetDeduplicationName(typeof(PlaceOrder)),
				A<CancellationToken>._))
			.Returns(new ValueTask<InboxEntry?>(new InboxEntry { MessageId = "m-10", RetryCount = 2 }));
		await using var host = await PumpHost.StartAsync(maxAttempts: 2, failHandler: true, reportsDeliveryCount: false, inboxStore: store);
		host.Receiver.Enqueue(host.Message(new PlaceOrder("o-10"), id: "m-10"));

		await host.Receiver.WaitForSettlementAsync("m-10");

		host.Receiver.Outcome("m-10").ShouldBe("dead-letter");
	}

	[Fact]
	public async Task Requeue_below_the_limit_counted_by_the_inbox_store()
	{
		var store = A.Fake<IInboxStore>();
		A.CallTo(() => store.GetEntryAsync(
				"m-11",
				MessageNameHelper.GetDeduplicationName(typeof(PlaceOrder)),
				A<CancellationToken>._))
			.Returns(new ValueTask<InboxEntry?>(new InboxEntry { MessageId = "m-11", RetryCount = 1 }));
		await using var host = await PumpHost.StartAsync(maxAttempts: 3, failHandler: true, reportsDeliveryCount: false, inboxStore: store);
		host.Receiver.Enqueue(host.Message(new PlaceOrder("o-11"), id: "m-11"));

		await host.WaitForHandledAsync(1);
		await Task.Delay(100);
		host.Clock.Advance(TimeSpan.FromSeconds(1));
		await host.Receiver.WaitForSettlementAsync("m-11");

		host.Receiver.Outcome("m-11").ShouldBe("requeue");
	}

	[Fact]
	public async Task Dead_letter_a_message_whose_type_is_unknown_without_invoking_any_handler()
	{
		await using var host = await PumpHost.StartAsync();
		var message = host.Message(new PlaceOrder("o-2"), id: "m-2");
		message.MessageType = "no.such.type";
		host.Receiver.Enqueue(message);

		await host.Receiver.WaitForSettlementAsync("m-2");

		host.Receiver.Outcome("m-2").ShouldBe("dead-letter");
		host.Handled.ShouldBeEmpty();
	}

	[Fact]
	public async Task Requeue_a_failing_message_after_the_backoff_then_dead_letter_it_at_the_attempt_limit()
	{
		await using var host = await PumpHost.StartAsync(maxAttempts: 2, failHandler: true);
		var first = host.Message(new PlaceOrder("o-3"), id: "m-3");
		first.DeliveryCount = 1;
		host.Receiver.Enqueue(first);

		await host.WaitForHandledAsync(1);
		await Task.Delay(100);
		host.Receiver.Outcome("m-3").ShouldBeNull("the requeue waits for the redelivery backoff");
		host.Clock.Advance(TimeSpan.FromSeconds(1));
		await host.Receiver.WaitForSettlementAsync("m-3");
		host.Receiver.Outcome("m-3").ShouldBe("requeue");

		var second = host.Message(new PlaceOrder("o-3"), id: "m-3");
		second.DeliveryCount = 2;
		host.Receiver.Enqueue(second);
		await host.Receiver.WaitForSettlementAsync("m-3", count: 2);
		host.Receiver.Outcome("m-3").ShouldBe("dead-letter");
	}

	[Fact]
	public async Task Requeue_and_never_acknowledge_a_message_the_inbox_reports_in_flight_elsewhere()
	{
		await using var host = await PumpHost.StartAsync(dispatcherResult: new InFlightElsewhereResult());
		host.Receiver.Enqueue(host.Message(new PlaceOrder("o-4"), id: "m-4"));

		await Task.Delay(100);
		host.Clock.Advance(TimeSpan.FromSeconds(1));
		await host.Receiver.WaitForSettlementAsync("m-4");

		host.Receiver.Outcome("m-4").ShouldBe("requeue");
	}

	[Fact]
	public async Task Dead_letter_a_message_with_no_tenant_on_an_endpoint_that_takes_its_tenant_from_the_message()
	{
		await using var host = await PumpHost.StartAsync(tenancy: EndpointTenancy.FromMessage);
		host.Receiver.Enqueue(host.Message(new PlaceOrder("o-5"), id: "m-5"));
		var tenanted = host.Message(new PlaceOrder("o-6"), id: "m-6", tenant: "tenant-a");
		host.Receiver.Enqueue(tenanted);

		await host.Receiver.WaitForSettlementAsync("m-5");
		await host.Receiver.WaitForSettlementAsync("m-6");

		host.Receiver.Outcome("m-5").ShouldBe("dead-letter");
		host.Receiver.Outcome("m-6").ShouldBe("ack", "LIVENESS: a message naming its tenant is handled");
		host.Tenants.ShouldBe(["tenant-a"]);
	}

	[Theory]
	[InlineData("tenant-a ", "a trailing space")]
	[InlineData(" tenant-a", "a leading space")]
	[InlineData("   ", "whitespace only")]
	public async Task Dead_letter_a_message_whose_named_tenant_is_not_a_usable_identifier(
		string tenant,
		string why)
	{
		// The tenant term here is PUBLISHER-SUPPLIED: on an endpoint that takes its tenant from the
		// message, it is read from the CloudEvent attribute or a message property, so whoever can write to
		// the broker chooses it. The branch previously admitted anything that was not null or "".
		//
		// A padded term is the dangerous one and it is not a formatting complaint. The term is compared
		// Ordinal in .NET, so "tenant-a " and "tenant-a" are two tenants here -- and SQL comparison
		// blank-pads the shorter operand under every collation, binary ones included, so to a relational
		// store they are ONE. Admitting the padded form lets a publisher address another tenant's
		// partition with a value this process believes is a different tenant.
		//
		// A whitespace-only term is a second, quieter shape: it is not the untenanted sentinel and not a
		// tenant, and the stored-value conversion maps whitespace to UNTENANTED -- so the same message is
		// tenanted at ingress and untenanted at the store.
		await using var host = await PumpHost.StartAsync(tenancy: EndpointTenancy.FromMessage);

		var bad = host.Message(new PlaceOrder("o-7"), id: "m-7", tenant: tenant);
		host.Receiver.Enqueue(bad);
		var good = host.Message(new PlaceOrder("o-8"), id: "m-8", tenant: "tenant-a");
		host.Receiver.Enqueue(good);

		await host.Receiver.WaitForSettlementAsync("m-7");
		await host.Receiver.WaitForSettlementAsync("m-8");

		host.Receiver.Outcome("m-7").ShouldBe(
			"dead-letter",
			$"a tenant term with {why} is not a usable identifier and must not reach a store");
		host.Receiver.Outcome("m-8").ShouldBe(
			"ack",
			"LIVENESS: an ordinary tenant term is still handled");
		// Only the well-formed tenant may be observed by a handler.
		host.Tenants.ShouldBe(["tenant-a"]);
	}

	[Fact]
	public async Task Dead_letter_a_message_whose_named_tenant_is_longer_than_any_provider_can_store()
	{
		// TenantId.MaxLength is 64 and every shipped relational column is NVARCHAR(64). Nothing on this
		// path checked length, so an over-length term reached the provider and failed there -- as a
		// truncation or a constraint error, far from the call that caused it. TenantId's own remarks say
		// rejecting at construction exists to prevent exactly that; this path never constructs one.
		await using var host = await PumpHost.StartAsync(tenancy: EndpointTenancy.FromMessage);

		var tooLong = new string('t', Excalibur.Dispatch.TenantId.MaxLength + 1);
		host.Receiver.Enqueue(host.Message(new PlaceOrder("o-9"), id: "m-9", tenant: tooLong));
		host.Receiver.Enqueue(host.Message(new PlaceOrder("o-10"), id: "m-10b", tenant: "tenant-a"));

		await host.Receiver.WaitForSettlementAsync("m-9");
		await host.Receiver.WaitForSettlementAsync("m-10b");

		host.Receiver.Outcome("m-9").ShouldBe(
			"dead-letter",
			"a tenant term no shipped provider can store whole must be refused where the cause is visible");
		host.Receiver.Outcome("m-10b").ShouldBe("ack", "LIVENESS: a tenant within the limit is handled");
	}

	[Fact]
	public async Task Not_settle_a_message_whose_delivery_was_lost_while_it_was_handled()
	{
		await using var host = await PumpHost.StartAsync(blockHandler: true);
		using var lost = new CancellationTokenSource();
		var message = host.Message(new PlaceOrder("o-7"), id: "m-7");
		TransportDeliveryLease.Attach(message, lost.Token);
		host.Receiver.Enqueue(message);

		await host.WaitForHandledAsync(1);
		await lost.CancelAsync();
		await Task.Delay(200);
		// Past any redelivery backoff, so a requeue would have happened by now if one were issued.
		host.Clock.Advance(TimeSpan.FromMinutes(2));
		await Task.Delay(300);

		host.Receiver.Outcome("m-7").ShouldBeNull("a lost delivery is left for the consumer that now holds it");
	}

	[Fact]
	public async Task Handle_messages_sharing_an_ordering_key_one_at_a_time_and_other_keys_concurrently()
	{
		await using var host = await PumpHost.StartAsync(maxConcurrent: 4, blockHandler: true);
		var a1 = host.Message(new PlaceOrder("a1"), id: "a1");
		a1.MessageGroupId = "A";
		var a2 = host.Message(new PlaceOrder("a2"), id: "a2");
		a2.MessageGroupId = "A";
		var b1 = host.Message(new PlaceOrder("b1"), id: "b1");
		b1.MessageGroupId = "B";
		host.Receiver.Enqueue(a1);
		host.Receiver.Enqueue(a2);
		host.Receiver.Enqueue(b1);

		await host.WaitForHandledAsync(2);
		await Task.Delay(200);
		host.Handled.OrderBy(static x => x, StringComparer.Ordinal).ToArray().ShouldBe(["a1", "b1"], customMessage: "a2 waits behind a1; b1 runs beside it");

		host.Release();
		await host.Receiver.WaitForSettlementAsync("a2");
		host.Handled.ShouldContain("a2");
	}

	[Fact]
	public async Task Place_the_decoded_cloud_event_where_the_pipeline_reads_it()
	{
		await using var host = await PumpHost.StartAsync();
		var message = host.Message(new PlaceOrder("o-8"), id: "m-8");
		var cloudEvent = new CloudNative.CloudEvents.CloudEvent
		{
			Id = "ce-1",
			Type = MessageNameHelper.GetDeclaredName(typeof(PlaceOrder))!,
			Source = new Uri("urn:test"),
			Data = message.Body.ToArray(),
		};
		message.ProviderData["cloudevent"] = cloudEvent;
		host.Receiver.Enqueue(message);

		await host.Receiver.WaitForSettlementAsync("m-8");

		host.CloudEvents.ShouldHaveSingleItem().Id.ShouldBe("ce-1");
	}

	[Fact]
	public async Task Key_the_message_on_its_redelivery_stable_identity()
	{
		await using var host = await PumpHost.StartAsync();
		host.Receiver.Enqueue(host.Message(new PlaceOrder("o-9"), id: "m-9"));

		await host.Receiver.WaitForSettlementAsync("m-9");

		host.MessageIds.ShouldBe(["m-9"]);
	}

	/// <summary>
	/// A message the pump receives is dispatched as received from outside the process, so middleware that must
	/// treat inbound traffic differently (signature verification, refusing plaintext) sees it as such.
	/// </summary>
	[Fact]
	public async Task Dispatch_the_message_as_received_from_outside_the_process()
	{
		await using var host = await PumpHost.StartAsync();
		host.Receiver.Enqueue(host.Message(new PlaceOrder("o-10"), id: "m-10"));

		await host.Receiver.WaitForSettlementAsync("m-10");

		host.Directions.ShouldBe([MessageDirection.Inbound]);
	}

	[Fact]
	public async Task Restore_a_protected_body_before_reading_it()
	{
		await using var host = await PumpHost.StartAsync(protector: new ReversingProtector());
		host.Receiver.Enqueue(host.Message(new PlaceOrder("o-12"), id: "m-12", protectedWith: "rev"));

		await host.Receiver.WaitForSettlementAsync("m-12");

		host.Receiver.Outcome("m-12").ShouldBe("ack");
		host.Handled.ShouldBe(["o-12"]);
	}

	[Fact]
	public async Task Restore_a_protected_cloud_event_data_before_reading_it()
	{
		await using var host = await PumpHost.StartAsync(protector: new ReversingProtector());
		var message = host.Message(new PlaceOrder("o-13"), id: "m-13");
		var cloudEvent = new CloudNative.CloudEvents.CloudEvent
		{
			Id = "ce-13",
			Type = MessageNameHelper.GetDeclaredName(typeof(PlaceOrder))!,
			Source = new Uri("urn:test"),
			Data = ReversingProtector.Reverse(message.Body.ToArray()),
			DataContentType = "application/octet-stream",
		};
		cloudEvent.SetAttributeFromString("dispatchencryption", "rev");
		message.ProviderData["cloudevent"] = cloudEvent;
		host.Receiver.Enqueue(message);

		await host.Receiver.WaitForSettlementAsync("m-13");

		host.Handled.ShouldBe(["o-13"]);
	}

	[Fact]
	public async Task Dead_letter_a_protected_body_when_no_protector_is_registered()
	{
		await using var host = await PumpHost.StartAsync();
		host.Receiver.Enqueue(host.Message(new PlaceOrder("o-14"), id: "m-14", protectedWith: "rev"));

		await host.Receiver.WaitForSettlementAsync("m-14");

		host.Receiver.Outcome("m-14").ShouldBe("dead-letter");
		host.Handled.ShouldBeEmpty();
	}

	[Fact]
	public async Task Dead_letter_a_message_a_receiver_marked_as_not_restorable()
	{
		await using var host = await PumpHost.StartAsync(protector: new ReversingProtector());
		var message = host.Message(new PlaceOrder("o-16"), id: "m-16");
		message.ProviderData["transport.payload-restore-failed"] = "the key was not found";
		host.Receiver.Enqueue(message);

		await host.Receiver.WaitForSettlementAsync("m-16");

		host.Receiver.Outcome("m-16").ShouldBe("dead-letter");
		host.Handled.ShouldBeEmpty();
	}

	[Fact]
	public async Task Dead_letter_a_protected_body_that_does_not_restore()
	{
		await using var host = await PumpHost.StartAsync(protector: new ReversingProtector());
		host.Receiver.Enqueue(host.Message(new PlaceOrder("o-15"), id: "m-15", protectedWith: "unknown"));

		await host.Receiver.WaitForSettlementAsync("m-15");

		host.Receiver.Outcome("m-15").ShouldBe("dead-letter");
		host.Handled.ShouldBeEmpty();
	}

	/// <summary>
	/// SAFETY: with more messages available than the limit and every handler held on a gate, the handlers
	/// running at once never exceed <c>MaxConcurrentMessages</c>. LIVENESS: once the gate opens every message is
	/// handled exactly once and acknowledged exactly once. A limit of one is the boundary.
	/// </summary>
	[Theory]
	[InlineData(1)]
	[InlineData(3)]
	public async Task Never_run_more_handlers_at_once_than_the_concurrency_limit_and_still_handle_every_message(int limit)
	{
		await using var host = await PumpHost.StartAsync(maxConcurrent: limit, blockHandler: true);
		var ids = Enqueue(host, count: (limit * 2) + 4);

		// Every message the pump will take while nothing completes is now with it, so any handler the limit
		// does not hold back has been started.
		await host.WaitForHandledAsync(limit);
		await WaitUntilAsync(() => host.Receiver.Unsettled >= limit * 2, "the pump takes what its buffer allows");
		(await ObservedAsync(() => host.MostRunning > limit)).ShouldBeFalse(
			$"SAFETY: more than {limit} handler(s) ran at once while the handlers were held");
		host.Handled.Count.ShouldBe(limit, "the messages past the limit wait for a running handler to finish");

		host.Release();
		foreach (var id in ids)
		{
			await host.Receiver.WaitForSettlementAsync(id);
		}

		host.MostRunning.ShouldBeLessThanOrEqualTo(limit, "SAFETY: the limit also holds while the backlog drains");
		host.Handled.OrderBy(static x => x, StringComparer.Ordinal).ToArray().ShouldBe(
			ids, "LIVENESS: every message is handled exactly once");
		foreach (var id in ids)
		{
			host.Receiver.Outcome(id).ShouldBe("ack");
			host.Receiver.Settlements(id).ShouldBe(1);
		}
	}

	/// <summary>
	/// SAFETY: the pump never holds more than twice <c>MaxConcurrentMessages</c> received and unsettled, however
	/// many the transport has ready: it asks the receiver only for what it has room for. LIVENESS: the rest are
	/// received as room appears, and every message is acknowledged.
	/// </summary>
	[Theory]
	[InlineData(1)]
	[InlineData(2)]
	public async Task Never_hold_more_unsettled_messages_than_twice_the_concurrency_limit_and_still_receive_the_rest(int limit)
	{
		await using var host = await PumpHost.StartAsync(maxConcurrent: limit, blockHandler: true);
		var ids = Enqueue(host, count: (limit * 2) + 5);

		await WaitUntilAsync(() => host.Receiver.Unsettled >= limit * 2, "the pump takes what its buffer allows");
		(await ObservedAsync(() => host.Receiver.MostUnsettled > limit * 2)).ShouldBeFalse(
			$"SAFETY: more than {limit * 2} message(s) were received and unsettled while the handlers were held");

		host.Release();
		foreach (var id in ids)
		{
			await host.Receiver.WaitForSettlementAsync(id);
		}

		host.Receiver.MostUnsettled.ShouldBeLessThanOrEqualTo(limit * 2, "SAFETY: the bound also holds while the backlog drains");
		foreach (var id in ids)
		{
			host.Receiver.Outcome(id).ShouldBe("ack", "LIVENESS: a message past the buffer is received once there is room");
		}
	}

	private static string[] Enqueue(PumpHost host, int count)
	{
		var ids = Enumerable.Range(0, count).Select(static i => $"b-{i:D2}").ToArray();
		foreach (var id in ids)
		{
			host.Receiver.Enqueue(host.Message(new PlaceOrder(id), id: id));
		}

		return ids;
	}

	private static async Task WaitUntilAsync(Func<bool> condition, string what)
	{
		var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
		while (!condition())
		{
			DateTime.UtcNow.ShouldBeLessThan(deadline, what);
			await Task.Delay(10);
		}
	}

	// Polls for a state that must never appear and returns as soon as it does. The window only bounds how long
	// a broken pump is given to show itself; a correct pump is also checked again after its backlog drains.
	private static async Task<bool> ObservedAsync(Func<bool> violation)
	{
		var deadline = DateTime.UtcNow + TimeSpan.FromMilliseconds(500);
		while (DateTime.UtcNow < deadline)
		{
			if (violation())
			{
				return true;
			}

			await Task.Delay(10);
		}

		return violation();
	}

	// Reverses the bytes; refuses any marker but "rev", as a real protector refuses a body it cannot authenticate.
	private sealed class ReversingProtector : ITransportPayloadProtector
	{
		public static byte[] Reverse(byte[] bytes) => [.. bytes.Reverse()];

		public ValueTask<ProtectedTransportPayload> ProtectAsync(ReadOnlyMemory<byte> payload, IMessageContext context, CancellationToken cancellationToken) =>
			ValueTask.FromResult(new ProtectedTransportPayload(Reverse(payload.ToArray()), "rev"));

		public ValueTask<ProtectedTransportPayload> ProtectSendAsync(ReadOnlyMemory<byte> payload, string? messageType, CancellationToken cancellationToken) =>
			ValueTask.FromResult(new ProtectedTransportPayload(Reverse(payload.ToArray()), "rev"));

		public ValueTask<ReadOnlyMemory<byte>> UnprotectAsync(ReadOnlyMemory<byte> payload, string marker, string? tenantId, CancellationToken cancellationToken) =>
			marker == "rev"
				? ValueTask.FromResult<ReadOnlyMemory<byte>>(Reverse(payload.ToArray()))
				: throw new InvalidOperationException("unknown protection scheme");
	}

	[MessageName("tests.pump.place-order")]
	internal sealed record PlaceOrder(string OrderId) : IDispatchAction;

	[Excalibur.Dispatch.MessageName("Tests.Pump.CancelOrder")]
	internal sealed record CancelOrder(string OrderId) : IDispatchAction;

	[Excalibur.Dispatch.MessageName("Tests.Pump.OrderNoted")]
	internal sealed record OrderNoted(string OrderId) : IDispatchEvent;

	internal sealed class OrderNotedHandler(PumpProbe probe) : IEventHandler<OrderNoted>
	{
		public ValueTask HandleAsync(OrderNoted @event, IMessageContext context, CancellationToken cancellationToken)
		{
			probe.Record(@event.OrderId);
			return ValueTask.CompletedTask;
		}
	}

	private sealed class InFlightElsewhereResult : IMessageResult
	{
		public bool Succeeded => false;

		public string? ErrorMessage => "held by another processor";

		public MessageDisposition Disposition => MessageDisposition.InFlightElsewhere;

		public object? ValidationResult => null;

		public object? AuthorizationResult => null;

		public IMessageProblemDetails? ProblemDetails => null;
	}

	internal sealed class PlaceOrderHandler(PumpProbe probe) : IActionHandler<PlaceOrder>
	{
		public async ValueTask HandleAsync(PlaceOrder action, IMessageContext context, CancellationToken cancellationToken)
		{
			probe.Record(action.OrderId);
			probe.Enter();
			try
			{
				if (probe.Block)
				{
					await probe.Gate.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
				}

				if (probe.Fail)
				{
					throw new TimeoutException("dependency down");
				}
			}
			finally
			{
				probe.Exit();
			}
		}
	}

	internal sealed class PumpProbe
	{
		public ConcurrentQueue<string> Handled { get; } = new();

		public TaskCompletionSource Gate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

		public bool Block { get; set; }

		public bool Fail { get; set; }

		private int _running;
		private int _mostRunning;

		/// <summary>The most handler invocations that were ever running at the same moment.</summary>
		public int MostRunning => Volatile.Read(ref _mostRunning);

		public void Record(string id) => Handled.Enqueue(id);

		public void Enter() => HighWater.Raise(ref _mostRunning, Interlocked.Increment(ref _running));

		public void Exit() => Interlocked.Decrement(ref _running);
	}

	private static class HighWater
	{
		public static void Raise(ref int mark, int value)
		{
			int seen;
			while (value > (seen = Volatile.Read(ref mark)) && Interlocked.CompareExchange(ref mark, value, seen) != seen)
			{
			}
		}
	}

	private sealed class CapturingDispatcher(IDispatcher inner, PumpHost host, IMessageResult? fixedResult) : IDispatcher
	{
		public IServiceProvider? ServiceProvider => inner.ServiceProvider;

		public ValueTask<IMessageResult> DispatchAsync<TMessage>(TMessage message, IMessageContext context, CancellationToken cancellationToken)
			where TMessage : IDispatchMessage
		{
			host.Observe(context);
			return fixedResult is not null ? new ValueTask<IMessageResult>(fixedResult) : inner.DispatchAsync(message, context, cancellationToken);
		}

		public ValueTask<MessageResult<TResponse>> DispatchAsync<TMessage, TResponse>(TMessage message, IMessageContext context, CancellationToken cancellationToken)
			where TMessage : IDispatchAction<TResponse> =>
			inner.DispatchAsync<TMessage, TResponse>(message, context, cancellationToken);
	}

	private sealed class PumpHost : IAsyncDisposable
	{
		private ServiceProvider _provider = null!;
		private IHostedService _pump = null!;
		private PumpProbe _probe = null!;

		public FakeReceiver Receiver { get; private set; } = null!;

		public FakeTimeProvider Clock { get; } = new();

		public ConcurrentQueue<string> Tenants { get; } = new();

		public ConcurrentQueue<string> MessageIds { get; } = new();

		public ConcurrentQueue<CloudNative.CloudEvents.CloudEvent> CloudEvents { get; } = new();

		public IReadOnlyCollection<string> Handled => _probe.Handled;

		public int MostRunning => _probe.MostRunning;

		public static async Task<PumpHost> StartAsync(
			bool hasDeadLetter = true,
			bool reportsDeliveryCount = true,
			IInboxStore? inboxStore = null,
			int maxAttempts = 5,
			int maxConcurrent = 1,
			bool failHandler = false,
			bool blockHandler = false,
			EndpointTenancy tenancy = EndpointTenancy.Single,
			IMessageResult? dispatcherResult = null,
			ITransportPayloadProtector? protector = null,
			Action<IServiceCollection>? configure = null,
			bool acknowledgeUnhandled = false)
		{
			var host = new PumpHost();
			host._probe = new PumpProbe { Fail = failHandler, Block = blockHandler };
			host.Receiver = new FakeReceiver(hasDeadLetter, reportsDeliveryCount);
			MessageTypeRegistry.RegisterType<PlaceOrder>();

			var services = new ServiceCollection();
			_ = services.AddLogging();
			_ = services.AddSingleton(host._probe);
			PrecompiledDirectDispatchRegistry.RegisterActionHandler<PlaceOrder, PlaceOrderHandler>();
			_ = services.AddScoped<IActionHandler<PlaceOrder>, PlaceOrderHandler>();
			configure?.Invoke(services);
			_ = services.AddDispatch(_ => { });
			_ = services.AddSingleton<IPayloadSerializer>(new JsonPayloadSerializer());
			_ = services.AddSingleton<TimeProvider>(host.Clock);
			_ = services.AddKeyedSingleton<ITransportReceiver>(Transport, host.Receiver);
			if (protector is not null)
			{
				_ = services.AddSingleton(protector);
			}
			if (inboxStore is not null)
			{
				_ = services.AddSingleton(inboxStore);
			}
			_ = services.AddTransportInboundPump(Transport, o =>
			{
				o.MaxDeliveryAttempts = maxAttempts;
				o.MaxConcurrentMessages = maxConcurrent;
				o.Tenancy = tenancy;
				o.AcknowledgeUnhandledMessages = acknowledgeUnhandled;
			});

			// Observe what the pump hands the pipeline, then let the real dispatcher run it.
			var dispatcherDescriptor = services.Last(d => d.ServiceType == typeof(IDispatcher));
			_ = services.Remove(dispatcherDescriptor);
			((IList<ServiceDescriptor>)services).Add(ServiceDescriptor.Describe(
				typeof(IDispatcher),
				sp => new CapturingDispatcher((IDispatcher)CreateInner(sp, dispatcherDescriptor), host, dispatcherResult),
				dispatcherDescriptor.Lifetime));

			host._provider = services.BuildServiceProvider();
			host._pump = host._provider.GetServices<IHostedService>().OfType<BackgroundService>()
				.Single(s => s.GetType().Name == "TransportInboundPump");
			try
			{
				await host._pump.StartAsync(CancellationToken.None);
			}
			catch
			{
				await host._provider.DisposeAsync();
				throw;
			}

			return host;
		}

		private static object CreateInner(IServiceProvider sp, ServiceDescriptor descriptor) =>
			descriptor.ImplementationInstance
			?? descriptor.ImplementationFactory?.Invoke(sp)
			?? ActivatorUtilities.CreateInstance(sp, descriptor.ImplementationType!);

		public void Observe(IMessageContext context)
		{
			if (context.MessageId is { } id)
			{
				MessageIds.Enqueue(id);
			}

			if (context.Items.TryGetValue("cloudevent", out var ce) && ce is CloudNative.CloudEvents.CloudEvent cloudEvent)
			{
				CloudEvents.Enqueue(cloudEvent);
			}

			if (context.GetTenantId() is { } tenant)
			{
				Tenants.Enqueue(tenant);
			}

			Directions.Enqueue(context.GetMessageDirection());
		}

		public System.Collections.Concurrent.ConcurrentQueue<MessageDirection> Directions { get; } = new();

		public TransportReceivedMessage Message(IDispatchMessage order, string id, string? tenant = null, string? protectedWith = null)
		{
			var serializer = _provider.GetRequiredService<IPayloadSerializer>();
			var properties = new Dictionary<string, object>(StringComparer.Ordinal);
			if (tenant is not null)
			{
				properties["tenant-id"] = tenant;
			}

			var body = serializer.SerializeObject(order, order.GetType());
			if (protectedWith is not null)
			{
				properties["DispatchEncryption"] = protectedWith;
				body = ReversingProtector.Reverse(body);
			}

			return new TransportReceivedMessage
			{
				DeliveryId = id,
				MessageId = id,
				Body = body,
				MessageType = MessageNameHelper.GetDeclaredName(order.GetType()),
				Properties = properties,
			};
		}

		public void Release() => _probe.Gate.TrySetResult();

		public async Task WaitForHandledAsync(int count)
		{
			var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
			while (_probe.Handled.Count < count)
			{
				DateTime.UtcNow.ShouldBeLessThan(deadline, $"expected {count} handler invocation(s)");
				await Task.Delay(10);
			}
		}

		public async ValueTask DisposeAsync()
		{
			Release();
			using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
			await _pump.StopAsync(stop.Token);
			await _provider.DisposeAsync();
		}
	}

	private sealed class JsonPayloadSerializer : IPayloadSerializer
	{
		public byte[] Serialize<T>(T value) => System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(value);

		public T Deserialize<T>(byte[] data) => System.Text.Json.JsonSerializer.Deserialize<T>(data)!;

		public byte GetCurrentSerializerId() => 1;

		public string GetCurrentSerializerName() => "json";

		public byte[] SerializeObject(object value, Type type) => System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(value, type);

		public object DeserializeObject(byte[] data, Type type) => System.Text.Json.JsonSerializer.Deserialize(data, type)!;
	}

	internal sealed class FakeReceiver(bool hasDeadLetter, bool reportsDeliveryCount) : ITransportReceiver
	{
		private readonly ConcurrentQueue<TransportReceivedMessage> _ready = new();
		private readonly ConcurrentDictionary<string, List<string>> _outcomes = new(StringComparer.Ordinal);
		private int _unsettled;
		private int _mostUnsettled;

		public string Source => Transport;

		/// <summary>Messages handed to the pump and not yet settled by it.</summary>
		public int Unsettled => Volatile.Read(ref _unsettled);

		/// <summary>The most messages that were ever handed to the pump and unsettled at the same moment.</summary>
		public int MostUnsettled => Volatile.Read(ref _mostUnsettled);

		public int Settlements(string id)
		{
			if (!_outcomes.TryGetValue(id, out var list))
			{
				return 0;
			}

			lock (list)
			{
				return list.Count;
			}
		}

		public void Enqueue(TransportReceivedMessage message) => _ready.Enqueue(message);

		public string? Outcome(string id) => _outcomes.TryGetValue(id, out var list) ? list[^1] : null;

		public async Task WaitForSettlementAsync(string id, int count = 1)
		{
			var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
			while (!_outcomes.TryGetValue(id, out var list) || list.Count < count)
			{
				DateTime.UtcNow.ShouldBeLessThan(deadline, $"message {id} was not settled");
				await Task.Delay(10);
			}
		}

		public async Task<IReadOnlyList<TransportReceivedMessage>> ReceiveAsync(int maxMessages, CancellationToken cancellationToken)
		{
			var batch = new List<TransportReceivedMessage>();
			while (batch.Count == 0)
			{
				while (batch.Count < maxMessages && _ready.TryDequeue(out var message))
				{
					batch.Add(message);
					HighWater.Raise(ref _mostUnsettled, Interlocked.Increment(ref _unsettled));
				}

				if (batch.Count == 0)
				{
					await Task.Delay(10, cancellationToken);
				}
			}

			return batch;
		}

		public Task AcknowledgeAsync(TransportReceivedMessage message, CancellationToken cancellationToken) => Record(message, "ack");

		public Task RejectAsync(TransportReceivedMessage message, string? reason, bool requeue, CancellationToken cancellationToken)
		{
			_reasons[message.DeliveryId] = reason;
			return Record(message, requeue ? "requeue" : "dead-letter");
		}

		private readonly ConcurrentDictionary<string, string?> _reasons = new(StringComparer.Ordinal);

		/// <summary>The reason the last rejection of this delivery carried.</summary>
		public string? Reason(string id) => _reasons.TryGetValue(id, out var reason) ? reason : null;

		public object? GetService(Type serviceType) =>
			serviceType == typeof(TransportReceiverCapabilities)
				? new TransportReceiverCapabilities { HasDeadLetterDestination = hasDeadLetter, ReportsDeliveryCount = reportsDeliveryCount }
				: null;

		public ValueTask DisposeAsync() => ValueTask.CompletedTask;

		private Task Record(TransportReceivedMessage message, string outcome)
		{
			_ = Interlocked.Decrement(ref _unsettled);
			_outcomes.AddOrUpdate(message.DeliveryId, _ => [outcome], (_, list) =>
			{
				lock (list)
				{
					list.Add(outcome);
				}

				return list;
			});
			return Task.CompletedTask;
		}
	}
}
