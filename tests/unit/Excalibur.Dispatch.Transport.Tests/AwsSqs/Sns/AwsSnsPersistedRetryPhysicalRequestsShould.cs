// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using System.Net;

using System.Text;
using System.Text.Json;

using Amazon.Runtime;
using Amazon.SimpleNotificationService;
using Amazon.SimpleNotificationService.Model;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Delivery.Handlers;
using Excalibur.Dispatch.Delivery.Registry;
using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.Middleware.Resilience;
using Excalibur.Dispatch.Options.Resilience;
using Excalibur.Dispatch.Serialization;
using Excalibur.Dispatch.Transport.Aws;
using Excalibur.Outbox.InMemory;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Excalibur.Dispatch.Transport.Tests.AwsSqs.Sns;

/// <summary>
/// Counts physical SDK HTTP requests under the persisted outbox retry owner. The controlled HTTP handler
/// replaces only the network boundary; the SDK, dispatcher, outbox processor and SNS bus are real.
/// These are local characterization controls, not AWS delivery or deduplication certification.
/// </summary>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Transport)]
[Trait("Pattern", "Regression")]
public sealed class AwsSnsPersistedRetryPhysicalRequestsShould
{
	private const string TopicArn = "arn:aws:sns:us-east-1:000000000000:physical-request-controls";

	[Fact]
	public async Task ConfirmTheRealSdkMakesTwoPhysicalRequestsWithOneConfiguredRetry()
	{
		using var handler = new CountingHandler(ResponseMode.Fail);
		using var http = new HttpClient(handler, disposeHandler: false);
		using var client = CreateClient(http);
		using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
		var error = await Should.ThrowAsync<AmazonSimpleNotificationServiceException>(() => client.PublishAsync(
			new PublishRequest { TopicArn = TopicArn, Message = "positive-sdk-retry-control" }, deadline.Token)).ConfigureAwait(false);
		error.StatusCode.ShouldBe(HttpStatusCode.InternalServerError);
		handler.Requests.ShouldBe(2, "MaxErrorRetry=1 means an initial physical request and one SDK retry");
	}

	[Fact]
	public async Task KeepOnePhysicalRequestPerPersistedAttemptWhenTheSendSdkRetriesAreDisabled()
	{
		using var handler = new CountingHandler(ResponseMode.Fail);
		using var http = new HttpClient(handler, disposeHandler: false);
		using var client = CreateClient(http, maxErrorRetry: 0);
		var state = new PublishState();
		await using var provider = Build(client, state);
		var message = await StageAsync(provider, "durable-two-attempts").ConfigureAwait(false);
		var processor = provider.GetRequiredService<IOutboxProcessor>();
		processor.Init("sqs-physical-characterization");
		using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
		(await processor.DispatchPendingMessagesAsync(deadline.Token).ConfigureAwait(false)).ShouldBe(0);
		await AwsPersistedOutboxObservation.AssertStateAsync(provider, message, OutboxStatus.Failed, Diagnostics(message, state, handler));
		await AwsPersistedOutboxObservation.AssertRetryCountAsync(provider, message, 1);
		state.PublishCalls.ShouldBe(1, Diagnostics(message, state, handler));
		handler.Requests.ShouldBe(1, Diagnostics(message, state, handler));
		await Task.Delay(TimeSpan.FromMilliseconds(1100), deadline.Token).ConfigureAwait(false); // delay-ok: the persisted retry floor must actually elapse before the next attempt is due -- that interval is the behaviour under test
		(await processor.DispatchPendingMessagesAsync(deadline.Token).ConfigureAwait(false)).ShouldBe(0);
		state.PublishCalls.ShouldBe(2, "each durable attempt invokes the bus once, without middleware multiplication");
		handler.Requests.ShouldBe(2, "each durable attempt must make one physical request with no SDK or foreground retry multiplication");
		await AwsPersistedOutboxObservation.AssertStateAsync(provider, message, OutboxStatus.DeadLettered, Diagnostics(message, state, handler));
		((global::Excalibur.Dispatch.Transport.Tests.AwsSqs.AwsEventBridgePersistedAcceptanceShould.RetainingQueue)provider.GetRequiredService<global::Excalibur.Dispatch.ErrorHandling.IDeadLetterQueue>()).AssertRetained(message, global::Excalibur.Dispatch.ErrorHandling.DeadLetterReason.MaxRetriesExceeded, 2);
		await AwsPersistedOutboxObservation.AssertRetryCountAsync(provider, message, 2, "terminal retirement records both observed attempts; handler and HTTP counts prove the final attempt");
		(await processor.DispatchPendingMessagesAsync(deadline.Token).ConfigureAwait(false)).ShouldBe(0);
		handler.Requests.ShouldBe(2, "the terminal outbox row must not start another SDK call");
	}

	[Fact]
	public async Task DeliverASuccessfulPersistedAttemptWithOnePhysicalRequest()
	{
		using var handler = new CountingHandler(ResponseMode.Success);
		using var http = new HttpClient(handler, disposeHandler: false);
		using var client = CreateClient(http, maxErrorRetry: 0);
		var state = new PublishState();
		await using var provider = Build(client, state);
		var message = await StageAsync(provider, "one-successful-request").ConfigureAwait(false);
		var processor = provider.GetRequiredService<IOutboxProcessor>();
		processor.Init("sqs-physical-success");
		using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
		(await processor.DispatchPendingMessagesAsync(deadline.Token).ConfigureAwait(false))
			.ShouldBe(1, Diagnostics(message, state, handler));
		await AwsPersistedOutboxObservation.AssertStateAsync(provider, message, OutboxStatus.Sent);
		((global::Excalibur.Dispatch.Transport.Tests.AwsSqs.AwsEventBridgePersistedAcceptanceShould.RetainingQueue)provider.GetRequiredService<global::Excalibur.Dispatch.ErrorHandling.IDeadLetterQueue>()).Entries.ShouldBeEmpty();
		await AwsPersistedOutboxObservation.AssertRetryCountAsync(provider, message, 0);
		state.PublishCalls.ShouldBe(1);
		handler.Requests.ShouldBe(1);
		(await processor.DispatchPendingMessagesAsync(deadline.Token).ConfigureAwait(false)).ShouldBe(0);
		handler.Requests.ShouldBe(1);
	}

	[Fact]
	public async Task CancelABlockedFirstPhysicalRequestWithoutRetryingOrConsumingThePersistedFailureBudget()
	{
		using var handler = new CountingHandler(ResponseMode.Block);
		using var http = new HttpClient(handler, disposeHandler: false);
		using var client = CreateClient(http, maxErrorRetry: 0);
		var state = new PublishState();
		await using var provider = Build(client, state);
		var message = await StageAsync(provider, "cancel-first-request").ConfigureAwait(false);
		var processor = provider.GetRequiredService<IOutboxProcessor>();
		processor.Init("sqs-physical-cancel");
		using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
		var running = processor.DispatchPendingMessagesAsync(cancellation.Token);
		try
		{
			_ = await Task.WhenAny(handler.Entered.Task, running)
				.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken).ConfigureAwait(false);
			handler.Entered.Task.IsCompleted.ShouldBeTrue(Diagnostics(message, state, handler));
			await cancellation.CancelAsync().ConfigureAwait(false);
			_ = await Should.ThrowAsync<OperationCanceledException>(() => running).ConfigureAwait(false);
			handler.Requests.ShouldBe(1);
			state.PublishCalls.ShouldBe(1);
			await AwsPersistedOutboxObservation.AssertNotStateAsync(provider, message, OutboxStatus.Sent);
			await AwsPersistedOutboxObservation.AssertNotStateAsync(provider, message, OutboxStatus.DeadLettered);
			await AwsPersistedOutboxObservation.AssertRetryCountAsync(provider, message, 0, "caller cancellation is not a retry-consuming transport failure");
			((global::Excalibur.Dispatch.Transport.Tests.AwsSqs.AwsEventBridgePersistedAcceptanceShould.RetainingQueue)provider.GetRequiredService<global::Excalibur.Dispatch.ErrorHandling.IDeadLetterQueue>()).Entries.ShouldBeEmpty();
		}
		finally
		{
			await cancellation.CancelAsync().ConfigureAwait(false);
			try { _ = await running.ConfigureAwait(false); }
			catch (OperationCanceledException) { }
		}
	}

	internal static AmazonSimpleNotificationServiceClient CreateClient(HttpClient http, int maxErrorRetry = 1, int maxStaleConnectionRetries = 0) =>
		new(new BasicAWSCredentials("controlled-access", "controlled-secret"),
		new AmazonSimpleNotificationServiceConfig
		{
			ServiceURL = "http://localhost:4566", AuthenticationRegion = "us-east-1", UseHttp = true,
			RetryMode = RequestRetryMode.Standard, MaxErrorRetry = maxErrorRetry,
			MaxStaleConnectionRetries = maxStaleConnectionRetries, HttpClientFactory = new OwnedHttpFactory(http),
		});

	internal static ServiceProvider Build(IAmazonSimpleNotificationService client, PublishState state, AwsSnsOptions? sendOptions = null)
	{
		var services = new ServiceCollection();
		services.AddLogging();
		services.AddSingleton<global::Excalibur.Dispatch.ErrorHandling.IDeadLetterQueue>(new global::Excalibur.Dispatch.Transport.Tests.AwsSqs.AwsEventBridgePersistedAcceptanceShould.RetainingQueue());
		services.AddDispatch(dispatch => dispatch.UseMiddleware<RetryMiddleware>());
		_ = services.AddMessageContextAccessor();
		services.AddPluggableSerializer(SerializerIds.SystemTextJson, new SystemTextJsonSerializer(), setAsCurrent: true);
		services.Configure<RetryOptions>(options =>
		{
			options.MaxRetryAttempts = 2;
			options.BaseDelay = TimeSpan.Zero;
			options.MaxDelay = TimeSpan.FromMilliseconds(1);
			options.UseJitter = false;
			options.RetryableExceptions.Add(typeof(AmazonSimpleNotificationServiceException));
		});
		services.AddSingleton(provider => new AwsSnsMessageBus(client, provider.GetRequiredService<IPayloadSerializer>(),
			sendOptions ?? new AwsSnsOptions { TopicArn = TopicArn },
			NullLogger<AwsSnsMessageBus>.Instance));
		services.AddScoped(provider => new PublishHandler(provider.GetRequiredService<AwsSnsMessageBus>(),
			provider.GetRequiredService<IMessageContextAccessor>(), state));
		services.AddExcalibur(builder => builder.AddOutbox(outbox => outbox.UseInMemory().WithProcessing(processing =>
			processing.MaxRetryCount(1).PollingInterval(TimeSpan.FromMilliseconds(20)).RetryDelay(TimeSpan.FromMilliseconds(10)))));
		services.Configure<InMemoryOutboxOptions>(options => options.FailureBackoffFloorSeconds = 1);
		AwsPersistedOutboxObservation.Register(services);
		var provider = services.BuildServiceProvider();
		HandlerInvokerRegistry.RegisterInvoker<PublishHandler, PhysicalRequestEvent>(
			static (handler, message, context, token) => handler.HandleAsync(message, context, token));
		provider.GetRequiredService<IHandlerRegistry>().Register(typeof(PhysicalRequestEvent), typeof(PublishHandler), expectsResponse: false);
		return provider;
	}

	internal static async Task<OutboundMessage> StageAsync(ServiceProvider provider, string value)
	{
		MessageTypeRegistry.RegisterType<PhysicalRequestEvent>();
		// OutboxProcessor.PrepareDispatchAsync consumes DispatchJsonSerializer's UTF-8 JSON.
		// The SNS bus uses the separately registered magic-byte IPayloadSerializer when publishing.
		var payload = JsonSerializer.SerializeToUtf8Bytes(new PhysicalRequestEvent(value));
		var message = new OutboundMessage(typeof(PhysicalRequestEvent).AssemblyQualifiedName!, payload, "local");
		await provider.GetRequiredService<IOutboxStore>().StageMessageAsync(message, TestContext.Current.CancellationToken).ConfigureAwait(false);
		return message;
	}

	private sealed record PhysicalRequestEvent(string Value) : IIntegrationEvent;
	private static string Diagnostics(OutboundMessage message, PublishState state, CountingHandler handler) =>
		$"Outbox status={message.Status}, retryCount={message.RetryCount}, lastError={message.LastError}, "
		+ $"handler publishes={state.PublishCalls}, physical HTTP requests={handler.Requests}.";
	internal sealed class PublishState { internal int PublishCalls; }
	private sealed class PublishHandler(AwsSnsMessageBus bus, IMessageContextAccessor accessor, PublishState state)
		: IEventHandler<PhysicalRequestEvent>
	{
		public ValueTask HandleAsync(PhysicalRequestEvent eventMessage, IMessageContext context, CancellationToken cancellationToken)
		{
			Interlocked.Increment(ref state.PublishCalls);
			return new ValueTask(bus.PublishAsync(eventMessage, accessor.MessageContext
				?? throw new InvalidOperationException("The real dispatcher did not establish its message context."), cancellationToken).AsTask());
		}
	}

	private sealed class OwnedHttpFactory(HttpClient client) : Amazon.Runtime.HttpClientFactory
	{
		public override HttpClient CreateHttpClient(IClientConfig clientConfig) => client;
		public override bool UseSDKHttpClientCaching(IClientConfig clientConfig) => false;
		public override bool DisposeHttpClientsAfterUse(IClientConfig clientConfig) => false;
	}

	internal enum ResponseMode { Fail, Success, Block }
	internal sealed class CountingHandler(ResponseMode mode, string errorCode = "InternalError", HttpStatusCode errorStatus = HttpStatusCode.InternalServerError) : HttpMessageHandler
	{
		private int _requests;
		internal int Requests => Volatile.Read(ref _requests);
		internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requests);
            Entered.TrySetResult();
            if (mode == ResponseMode.Block)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            }
            var xml = mode == ResponseMode.Fail
                ? $"<ErrorResponse xmlns=\"http://sns.amazonaws.com/doc/2010-03-31/\"><Error><Type>Receiver</Type><Code>{errorCode}</Code><Message>CONTROLLED-SNS-FAULT</Message></Error><RequestId>controlled-request</RequestId></ErrorResponse>"
                : "<PublishResponse xmlns=\"http://sns.amazonaws.com/doc/2010-03-31/\"><PublishResult><MessageId>controlled-message-id</MessageId></PublishResult><ResponseMetadata><RequestId>controlled-request</RequestId></ResponseMetadata></PublishResponse>";
            return new HttpResponseMessage(mode == ResponseMode.Fail ? errorStatus : HttpStatusCode.OK)
            {
                Content = new StringContent(xml, Encoding.UTF8, "text/xml"),
            };
        }
    }
}
