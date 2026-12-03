// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

#pragma warning disable CA2012 // FakeItEasy .Returns() stores ValueTask

using Excalibur.Dispatch.Transport.Tests.CloudEvents;
using Amazon.SQS;
using Amazon.SQS.Model;

using Excalibur.Dispatch;
using Excalibur.Dispatch.CloudEvents;
using Excalibur.Dispatch.Options.CloudEvents;
using Excalibur.Dispatch.Serialization;
using Excalibur.Dispatch.Transport.Aws;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Excalibur.Dispatch.Transport.Tests.AwsSqs.Sqs;

[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Transport)]
public sealed class AwsSqsMessageBusShould : IAsyncDisposable
{
	private readonly IAmazonSQS _sqsClient;
	private readonly IPayloadSerializer _serializer;
	private readonly AwsSqsOptions _options;
	private readonly AwsSqsMessageBus _bus;

	public AwsSqsMessageBusShould()
	{
		_sqsClient = A.Fake<IAmazonSQS>();
		_serializer = A.Fake<IPayloadSerializer>();
		_options = new AwsSqsOptions { QueueUrl = new Uri("https://sqs.us-east-1.amazonaws.com/123456789/test-queue") };

		A.CallTo(() => _serializer.SerializeObject(A<object>._, A<Type>._))
			.Returns([1, 2, 3]);

		A.CallTo(() => _sqsClient.SendMessageAsync(A<SendMessageRequest>._, A<CancellationToken>._))
			.Returns(Task.FromResult(new SendMessageResponse()));

		_bus = new AwsSqsMessageBus(
			_sqsClient,
			_serializer,
			_options,
			NullLogger<AwsSqsMessageBus>.Instance);
	}

	[Fact]
	public async Task PublishAction_InitializesMessageAttributes_AndSendsMessage()
	{
		var action = A.Fake<IDispatchAction>();
		var context = FakeMessageContexts.Create();

		await _bus.PublishAsync(action, context, CancellationToken.None);

		A.CallTo(() => _sqsClient.SendMessageAsync(
				A<SendMessageRequest>.That.Matches(r => r.MessageAttributes != null && r.MessageAttributes.Count > 0),
				A<CancellationToken>._))
			.MustHaveHappenedOnceExactly();
	}

	[Fact]
	public async Task PublishEvent_InitializesMessageAttributes_AndSendsMessage()
	{
		var evt = A.Fake<IDispatchEvent>();
		var context = FakeMessageContexts.Create();

		await _bus.PublishAsync(evt, context, CancellationToken.None);

		A.CallTo(() => _sqsClient.SendMessageAsync(
				A<SendMessageRequest>.That.Matches(r => r.MessageAttributes != null && r.MessageAttributes.Count > 0),
				A<CancellationToken>._))
			.MustHaveHappenedOnceExactly();
	}

	[Fact]
	public async Task PublishDocument_InitializesMessageAttributes_AndSendsMessage()
	{
		var doc = A.Fake<IDispatchDocument>();
		var context = FakeMessageContexts.Create();

		await _bus.PublishAsync(doc, context, CancellationToken.None);

		A.CallTo(() => _sqsClient.SendMessageAsync(
				A<SendMessageRequest>.That.Matches(r => r.MessageAttributes != null && r.MessageAttributes.Count > 0),
				A<CancellationToken>._))
			.MustHaveHappenedOnceExactly();
	}

	[Fact]
	public async Task ThrowWhenActionIsNull()
	{
		var context = FakeMessageContexts.Create();

		await Should.ThrowAsync<ArgumentNullException>(
			() => _bus.PublishAsync((IDispatchAction)null!, context, CancellationToken.None).AsTask());
	}

	[Fact]
	public async Task ThrowWhenEventIsNull()
	{
		var context = FakeMessageContexts.Create();

		await Should.ThrowAsync<ArgumentNullException>(
			() => _bus.PublishAsync((IDispatchEvent)null!, context, CancellationToken.None).AsTask());
	}

	[Fact]
	public async Task ThrowWhenDocumentIsNull()
	{
		var context = FakeMessageContexts.Create();

		await Should.ThrowAsync<ArgumentNullException>(
			() => _bus.PublishAsync((IDispatchDocument)null!, context, CancellationToken.None).AsTask());
	}

	[Fact]
	public async Task ThrowWhenContextIsNull()
	{
		var action = A.Fake<IDispatchAction>();

		await Should.ThrowAsync<ArgumentNullException>(
			() => _bus.PublishAsync(action, null!, CancellationToken.None).AsTask());
	}

	[Fact]
	public async Task ThrowWhenQueueUrlNotConfigured()
	{
		// Arrange
		var opts = new AwsSqsOptions(); // No QueueUrl
		var bus = new AwsSqsMessageBus(
			_sqsClient, _serializer, opts, NullLogger<AwsSqsMessageBus>.Instance);
		var action = A.Fake<IDispatchAction>();
		var context = FakeMessageContexts.Create();

		// Act & Assert
		await Should.ThrowAsync<InvalidOperationException>(
			() => bus.PublishAsync(action, context, CancellationToken.None).AsTask());
	}

	[Fact]
	public async Task PublishEvent_WhenCloudEventsConfigured_EmitsCloudEventAttributesOnDefaultSend()
	{
		// This is the 2hgehp regression arm: CloudEvents must be on the ORDINARY send path once a
		// mapper is registered, with no separate opt-in call at the publish site. Only the AWS SDK
		// boundary (IAmazonSQS) is faked -- the mapper, bridge, and envelope converter are the real
		// production types, so a mapper that silently drops attributes would fail this test.
		var cloudEventOptions = Microsoft.Extensions.Options.Options.Create(new CloudEventOptions());
		var mapper = new AwsSqsCloudEventAdapter(cloudEventOptions, TestCloudEventSerializers.Reflection, NullLogger<AwsSqsCloudEventAdapter>.Instance);
		var bridge = new EnvelopeCloudEventBridge(
			new CloudEventEnvelopeConverter(cloudEventOptions.Value),
			[new CloudEventEncoderAdapter<SendMessageRequest>(mapper)]);

		var bus = new AwsSqsMessageBus(
			_sqsClient,
			_serializer,
			Microsoft.Extensions.Options.Options.Create(_options),
			Microsoft.Extensions.Options.Options.Create(new AwsSqsFifoOptions()),
			NullLogger<AwsSqsMessageBus>.Instance,
			bridge,
			mapper);

		var evt = new TestCloudEventBusEvent();
		var context = FakeMessageContexts.Create();
		A.CallTo(() => context.Items).Returns(new Dictionary<string, object>(StringComparer.Ordinal));
		A.CallTo(() => context.MessageId).Returns(Guid.NewGuid().ToString());

		SendMessageRequest? captured = null;
		A.CallTo(() => _sqsClient.SendMessageAsync(A<SendMessageRequest>._, A<CancellationToken>._))
			.Invokes((SendMessageRequest r, CancellationToken _) => captured = r)
			.Returns(Task.FromResult(new SendMessageResponse()));

		await bus.PublishAsync(evt, context, CancellationToken.None);

		_ = captured.ShouldNotBeNull();
		captured.MessageAttributes.ShouldContainKey("ce-specversion");
		captured.MessageAttributes.ShouldContainKey("ce-id");
		captured.MessageAttributes["ce-type"].StringValue.ShouldContain(nameof(TestCloudEventBusEvent));
	}

	[MessageName("tests.AwsSqsMessageBusShould.TestCloudEventBusEvent")]
	private sealed class TestCloudEventBusEvent : IDispatchEvent
	{
	}

	[Fact]
	public async Task DisposeClient()
	{
		// Act
		await _bus.DisposeAsync();

		// Assert
		A.CallTo(() => _sqsClient.Dispose()).MustHaveHappenedOnceExactly();
	}

	public async ValueTask DisposeAsync()
	{
		await _bus.DisposeAsync();
		_sqsClient.Dispose();
	}
}

#pragma warning restore CA2012
