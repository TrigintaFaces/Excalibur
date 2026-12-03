// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

#pragma warning disable CA2012 // Use ValueTasks correctly -- FakeItEasy .Returns() stores ValueTask

using Excalibur.Dispatch.Transport;
using Excalibur.Dispatch.Transport.RabbitMQ;

using Microsoft.Extensions.Logging.Abstractions;

using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace Excalibur.Dispatch.Transport.Tests.RabbitMQ;

/// <summary>
/// Unit tests for <see cref="RabbitMqTransportSubscriber"/>.
/// Validates push-based subscription, message settlement, error handling, and disposal.
/// </summary>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Transport)]
public sealed class RabbitMqTransportSubscriberShould : IAsyncDisposable
{
	private const string TestSource = "orders-queue";
	private const string TestQueueName = "orders-queue";
	private readonly IChannel _fakeChannel;
	private readonly RabbitMqTransportSubscriber _sut;

	public RabbitMqTransportSubscriberShould()
	{
		_fakeChannel = A.Fake<IChannel>();
		_sut = new RabbitMqTransportSubscriber(
			_fakeChannel,
			TestSource,
			TestQueueName,
			NullLogger<RabbitMqTransportSubscriber>.Instance);
	}

	[Fact]
	public void Expose_source_from_constructor()
	{
		_sut.Source.ShouldBe(TestSource);
	}

	[Fact]
	public void Throw_when_channel_is_null()
	{
		Should.Throw<ArgumentNullException>(() =>
			new RabbitMqTransportSubscriber(
				null!,
				TestSource,
				TestQueueName,
				NullLogger<RabbitMqTransportSubscriber>.Instance));
	}

	[Fact]
	public void Throw_when_source_is_null()
	{
		Should.Throw<ArgumentNullException>(() =>
			new RabbitMqTransportSubscriber(
				A.Fake<IChannel>(),
				null!,
				TestQueueName,
				NullLogger<RabbitMqTransportSubscriber>.Instance));
	}

	[Fact]
	public void Throw_when_queueName_is_null()
	{
		Should.Throw<ArgumentNullException>(() =>
			new RabbitMqTransportSubscriber(
				A.Fake<IChannel>(),
				TestSource,
				null!,
				NullLogger<RabbitMqTransportSubscriber>.Instance));
	}

	[Fact]
	public void Throw_when_logger_is_null()
	{
		Should.Throw<ArgumentNullException>(() =>
			new RabbitMqTransportSubscriber(
				A.Fake<IChannel>(),
				TestSource,
				TestQueueName,
				null!));
	}

	[Fact]
	public async Task Throw_when_handler_is_null()
	{
		using var cts = new CancellationTokenSource();

		await Should.ThrowAsync<ArgumentNullException>(
			() => _sut.SubscribeAsync(null!, cts.Token));
	}

	[Fact]
	public async Task Apply_prefetch_qos_when_prefetch_is_configured()
	{
		var channel = A.Fake<IChannel>();

		// SubscribeAsync does not return on its own: it registers the consumer and then parks on
		// Task.Delay(Timeout.Infinite, token), so the token is how the call ends. Cancelling it on a
		// wall-clock timer made that a race the test had to win. The subscription registering is the
		// event we are actually waiting for, so cancel on THAT instead of after a fixed duration --
		// no clock, nothing to lose under load.
		//
		// It also removes the failure mode that made this flaky rather than merely slow. A timer can
		// fire during BasicQosAsync, which runs BEFORE the try block that treats cancellation as a
		// clean stop, so the call threw TaskCanceledException at the caller instead of returning.
		// Cancelling here cannot: by the time this runs, BasicQos has already completed.
		using var cts = new CancellationTokenSource();

		_ = A.CallTo(() => channel.BasicConsumeAsync(
				A<string>._,
				A<bool>._,
				A<string>._,
				A<bool>._,
				A<bool>._,
				A<IDictionary<string, object?>>._,
				A<IAsyncBasicConsumer>._,
				A<CancellationToken>._))
			.Invokes(() => cts.Cancel())
			.Returns(Task.FromResult("consumer-tag"));
		_ = A.CallTo(() => channel.BasicCancelAsync(
				A<string>._,
				A<bool>._,
				A<CancellationToken>._))
			.Returns(Task.CompletedTask);

		var sut = new RabbitMqTransportSubscriber(
			channel,
			TestSource,
			TestQueueName,
			NullLogger<RabbitMqTransportSubscriber>.Instance,
			prefetchCount: 25,
			prefetchGlobal: false);

		await sut.SubscribeAsync(static (_, _) => Task.FromResult(MessageAction.Acknowledge), cts.Token);

		A.CallTo(() => channel.BasicQosAsync(
				prefetchSize: 0,
				prefetchCount: (ushort)25,
				global: false,
				cancellationToken: A<CancellationToken>._))
			.MustHaveHappenedOnceExactly();
	}

	[Fact]
	public async Task End_the_subscription_with_an_error_when_the_broker_closes_the_channel()
	{
		// The subscription used to park on an infinite delay, so a channel the broker closed left it neither
		// returning nor throwing: deliveries stopped and nothing reported it, and a reconnect decorator, which
		// restarts a subscription when it ends, could not tell.
		var channel = A.Fake<IChannel>();
		AsyncEventHandler<ShutdownEventArgs>? shutdown = null;
		A.CallTo(channel).Where(call => call.Method.Name == "add_ChannelShutdownAsync")
			.Invokes(call => shutdown = call.GetArgument<AsyncEventHandler<ShutdownEventArgs>>(0));
		var consuming = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		_ = A.CallTo(() => channel.BasicConsumeAsync(
				A<string>._, A<bool>._, A<string>._, A<bool>._, A<bool>._,
				A<IDictionary<string, object?>>._, A<IAsyncBasicConsumer>._, A<CancellationToken>._))
			.Invokes(() => consuming.TrySetResult())
			.Returns(Task.FromResult("consumer-tag"));
		await using var sut = new RabbitMqTransportSubscriber(
			channel, TestSource, TestQueueName, NullLogger<RabbitMqTransportSubscriber>.Instance);
		using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));

		var run = sut.SubscribeAsync(static (_, _) => Task.FromResult(MessageAction.Acknowledge), stop.Token);
		await consuming.Task.WaitAsync(TimeSpan.FromSeconds(10));
		shutdown.ShouldNotBeNull("the subscription watches its channel");
		await shutdown(channel, new ShutdownEventArgs(ShutdownInitiator.Peer, 404, "NOT_FOUND - no queue 'orders-queue'"));

		var error = await Should.ThrowAsync<InvalidOperationException>(() => run.WaitAsync(TimeSpan.FromSeconds(10)));
		error.Message.ShouldContain("NOT_FOUND");
	}

	[Fact]
	public async Task Leave_a_connection_loss_to_automatic_recovery()
	{
		// A connection loss also shuts the channel down, and automatic recovery (on by default) reopens it and the
		// consumer. Ending the subscription there would defeat that, so it keeps running until cancelled.
		var channel = A.Fake<IChannel>();
		AsyncEventHandler<ShutdownEventArgs>? shutdown = null;
		A.CallTo(channel).Where(call => call.Method.Name == "add_ChannelShutdownAsync")
			.Invokes(call => shutdown = call.GetArgument<AsyncEventHandler<ShutdownEventArgs>>(0));
		var consuming = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		_ = A.CallTo(() => channel.BasicConsumeAsync(
				A<string>._, A<bool>._, A<string>._, A<bool>._, A<bool>._,
				A<IDictionary<string, object?>>._, A<IAsyncBasicConsumer>._, A<CancellationToken>._))
			.Invokes(() => consuming.TrySetResult())
			.Returns(Task.FromResult("consumer-tag"));
		await using var sut = new RabbitMqTransportSubscriber(
			channel, TestSource, TestQueueName, NullLogger<RabbitMqTransportSubscriber>.Instance);
		using var stop = new CancellationTokenSource();

		var run = sut.SubscribeAsync(static (_, _) => Task.FromResult(MessageAction.Acknowledge), stop.Token);
		await consuming.Task.WaitAsync(TimeSpan.FromSeconds(10));
		await shutdown!(channel, new ShutdownEventArgs(ShutdownInitiator.Library, 541, "End of stream"));
		await Task.Delay(200);

		run.IsCompleted.ShouldBeFalse("the subscription waits for automatic recovery instead of ending");
		await stop.CancelAsync();
		await run.WaitAsync(TimeSpan.FromSeconds(10));
	}

	[Fact]
	public async Task Return_normally_when_the_subscription_is_cancelled()
	{
		// LIVENESS partner: stopping the subscription closes nothing in error.
		var channel = A.Fake<IChannel>();
		using var stop = new CancellationTokenSource();
		_ = A.CallTo(() => channel.BasicConsumeAsync(
				A<string>._, A<bool>._, A<string>._, A<bool>._, A<bool>._,
				A<IDictionary<string, object?>>._, A<IAsyncBasicConsumer>._, A<CancellationToken>._))
			.Invokes(() => stop.Cancel())
			.Returns(Task.FromResult("consumer-tag"));
		await using var sut = new RabbitMqTransportSubscriber(
			channel, TestSource, TestQueueName, NullLogger<RabbitMqTransportSubscriber>.Instance);

		await sut.SubscribeAsync(static (_, _) => Task.FromResult(MessageAction.Acknowledge), stop.Token)
			.WaitAsync(TimeSpan.FromSeconds(10));
	}

	[Fact]
	public async Task Skip_prefetch_qos_when_prefetch_is_zero()
	{
		var channel = A.Fake<IChannel>();

		// SubscribeAsync does not return on its own: it registers the consumer and then parks on
		// Task.Delay(Timeout.Infinite, token), so the token is how the call ends. Cancelling it on a
		// wall-clock timer made that a race the test had to win. The subscription registering is the
		// event we are actually waiting for, so cancel on THAT instead of after a fixed duration --
		// no clock, nothing to lose under load.
		//
		// It also removes the failure mode that made this flaky rather than merely slow. A timer can
		// fire during BasicQosAsync, which runs BEFORE the try block that treats cancellation as a
		// clean stop, so the call threw TaskCanceledException at the caller instead of returning.
		// Cancelling here cannot: by the time this runs, BasicQos has already completed.
		using var cts = new CancellationTokenSource();

		_ = A.CallTo(() => channel.BasicConsumeAsync(
				A<string>._,
				A<bool>._,
				A<string>._,
				A<bool>._,
				A<bool>._,
				A<IDictionary<string, object?>>._,
				A<IAsyncBasicConsumer>._,
				A<CancellationToken>._))
			.Invokes(() => cts.Cancel())
			.Returns(Task.FromResult("consumer-tag"));
		_ = A.CallTo(() => channel.BasicCancelAsync(
				A<string>._,
				A<bool>._,
				A<CancellationToken>._))
			.Returns(Task.CompletedTask);

		var sut = new RabbitMqTransportSubscriber(
			channel,
			TestSource,
			TestQueueName,
			NullLogger<RabbitMqTransportSubscriber>.Instance);

		await sut.SubscribeAsync(static (_, _) => Task.FromResult(MessageAction.Acknowledge), cts.Token);

		A.CallTo(() => channel.BasicQosAsync(
				prefetchSize: A<uint>._,
				prefetchCount: A<ushort>._,
				global: A<bool>._,
				cancellationToken: A<CancellationToken>._))
			.MustNotHaveHappened();
	}

	[Fact]
	public void Return_channel_via_GetService()
	{
		var result = _sut.GetService(typeof(IChannel));
		result.ShouldBe(_fakeChannel);
	}

	[Fact]
	public void Return_null_for_unknown_service_type()
	{
		var result = _sut.GetService(typeof(string));
		result.ShouldBeNull();
	}

	[Fact]
	public void Throw_when_GetService_type_is_null()
	{
		Should.Throw<ArgumentNullException>(() => _sut.GetService(null!));
	}

	[Fact]
	public async Task Complete_without_throwing_on_DisposeAsync()
	{
		// Should not throw
		await _sut.DisposeAsync();
	}

	[Fact]
	public async Task Be_idempotent_on_multiple_DisposeAsync_calls()
	{
		// Both calls should complete without throwing
		await _sut.DisposeAsync();
		await _sut.DisposeAsync();
	}

	[Fact]
	public void Implement_ITransportSubscriber()
	{
		var subscriber = _sut as ITransportSubscriber;
		subscriber.ShouldNotBeNull();
		subscriber.Source.ShouldBe(TestSource);
	}

	[Fact]
	public void Implement_IAsyncDisposable()
	{
		var disposable = _sut as IAsyncDisposable;
		disposable.ShouldNotBeNull();
	}

	public async ValueTask DisposeAsync()
	{
		await _sut.DisposeAsync();
		_fakeChannel.Dispose();
	}
}
