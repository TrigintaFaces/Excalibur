// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text;

using Confluent.Kafka;

using Excalibur.Dispatch.Transport;
using Excalibur.Dispatch.Transport.Kafka;

using Tests.Shared.Fixtures;

namespace Excalibur.Dispatch.Integration.Tests.Transport.Kafka;

/// <summary>
/// Regression lock for bd-9b8dbc: the Kafka transport advertised a subscribe/consume path
/// (<c>AddKafkaTransport</c> registers a keyed <see cref="ITransportSubscriber"/>) but the path was
/// inert at runtime — <c>KafkaTransportServiceCollectionExtensions</c> resolved
/// <c>IConsumer&lt;string, byte[]&gt;</c> from DI, yet no <c>IConsumer&lt;string, byte[]&gt;</c> was ever
/// registered, so resolving the keyed subscriber threw <see cref="InvalidOperationException"/>
/// ("no service for type ... has been registered"). The fix registers a configured
/// <c>IConsumer&lt;string, byte[]&gt;</c> (GroupId, manual-commit) and wires the subscriber
/// (<c>KafkaTransportServiceCollectionExtensions.cs:247-253</c> consumer registration;
/// <c>:377-397</c> subscriber composition).
/// <para>
/// This is an author≠impl lock: authored by TestsDeveloper, independent of the implementer.
/// It exercises the DI-wired path end-to-end against a real Kafka broker (it does NOT hand-build
/// the consumer/subscriber the way the existing <c>KafkaTransportSubscriberIntegrationShould</c>
/// /<c>KafkaTransportReceiverIntegrationShould</c> tests do — those bypass DI and so could not
/// catch this bug). The existing unit test
/// <c>TransportSubscriberDiRegistrationShould.Kafka_RegistersKeyedITransportSubscriber</c> only
/// inspects the <c>ServiceCollection</c> descriptors and never builds the provider, so it passed
/// even on the pre-fix code.
/// </para>
/// <para>
/// <strong>Non-vacuity:</strong> RED on the pre-fix wiring — resolving
/// <c>IConsumer&lt;string, byte[]&gt;</c> (and therefore the keyed <see cref="ITransportSubscriber"/>)
/// throws because no consumer is registered, failing <see cref="MapResolvesConsumerTest"/> at the
/// resolution call and <see cref="DeliversEndToEndTest"/> at subscriber resolution. The impl fix
/// (bd-9b8dbc) was committed prior to this lock; the production RED-proof is therefore the
/// reasoned pre-fix-throw above. Real-Kafka, NON-SKIPPED (per
/// <c>verify-against-real-infra-not-mock</c>): a mocked consumer would certify the broken wiring.
/// </para>
/// </summary>
[Collection(ContainerCollections.Kafka)]
[Trait(TraitNames.Category, TestCategories.Integration)]
[Trait("Database", "Kafka")]
[Trait(TraitNames.Component, TestComponents.Transport)]
[Trait(TraitNames.Pattern, "Regression")]
public sealed class KafkaTransportDiWiringIntegrationShould
{
	private static readonly TimeSpan SubscriptionTimeout = TimeSpan.FromSeconds(30);

	private readonly KafkaContainerFixture _fixture;
	private readonly ITestOutputHelper _output;

	public KafkaTransportDiWiringIntegrationShould(KafkaContainerFixture fixture, ITestOutputHelper output)
	{
		_fixture = fixture;
		_output = output;
	}

	[Fact]
	public async Task AddKafkaTransport_RegistersResolvableConsumerAndSubscriber()
	{
		// NON-SKIPPED: the lock must run against real infrastructure, never skip itself.
		_fixture.DockerAvailable.ShouldBeTrue(
			_fixture.InitializationError ?? "Kafka container must be available — this lock is never skipped.");

		// Arrange — wire the transport exactly the way a consumer would, through the public DI entry point.
		var transportName = $"kafka-di-{Guid.NewGuid():N}";
		var groupId = $"grp-{Guid.NewGuid():N}";

		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddKafkaTransport(transportName, kafka =>
			kafka.BootstrapServers(_fixture.BootstrapServers)
				// The test container has no TLS listener; opt out explicitly rather than have the
				// transport connect in the clear under a posture that says it will not.
				.RequireTls(false)
				.ConfigureConsumer(consumer => consumer
					.GroupId(groupId)
					.AutoOffsetReset(KafkaOffsetReset.Earliest)
					.EnableAutoCommit(false)));

		// The keyed subscriber is composed with a telemetry decorator that is IAsyncDisposable-only,
		// so the provider must be disposed asynchronously.
		await using var provider = services.BuildServiceProvider();

		// Act + Assert — pre-fix these resolutions throw because no IConsumer<string, byte[]> is
		// registered; the subscriber factory depends on it. This is the bug bd-9b8dbc fixed.
		var consumer = provider.GetRequiredService<IConsumer<string, byte[]>>();
		consumer.ShouldNotBeNull();

		var subscriber = provider.GetRequiredKeyedService<ITransportSubscriber>(transportName);
		subscriber.ShouldNotBeNull();
	}

	[Fact]
	public async Task DiWiredSubscriber_ReceivesMessagePublishedToTopic_EndToEnd()
	{
		// NON-SKIPPED: real-Kafka end-to-end is the only thing that proves the wiring delivers.
		_fixture.DockerAvailable.ShouldBeTrue(
			_fixture.InitializationError ?? "Kafka container must be available — this lock is never skipped.");

		// The subscription topic and consumer group are independent configuration values.
		var topic = $"kafka-di-e2e-{Guid.NewGuid():N}";
		var groupId = $"kafka-di-group-{Guid.NewGuid():N}";
		var transportName = $"kafka-di-{Guid.NewGuid():N}";

		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddKafkaTransport(transportName, kafka =>
			kafka.BootstrapServers(_fixture.BootstrapServers)
				// The test container has no TLS listener; opt out explicitly.
				.RequireTls(false)
				.ConfigureConsumer(consumer => consumer
					.GroupId(groupId)
					.AutoOffsetReset(KafkaOffsetReset.Earliest)
					.EnableAutoCommit(false)));
		_ = services.Configure<KafkaOptions>(transportName, options => options.Topic = topic);

		await using var provider = services.BuildServiceProvider();

		// Resolve the subscriber via the wired DI path (throws pre-fix).
		var subscriber = provider.GetRequiredKeyedService<ITransportSubscriber>(transportName);

		// Publish a message to the topic before subscribing; AutoOffsetReset.Earliest delivers it.
		var expectedBody = Encoding.UTF8.GetBytes($"di-wired-payload-{Guid.NewGuid():N}");
		await ProduceMessageAsync(topic, "di-key", "di-msg-1", expectedBody).ConfigureAwait(false);

		TransportReceivedMessage? received = null;
		using var cts = new CancellationTokenSource();
		cts.CancelAfter(SubscriptionTimeout);

		// Act — drive the consume loop through the DI-wired subscriber.
		await subscriber.SubscribeAsync(
			(msg, ct) =>
			{
				received = msg;
				cts.Cancel();
				return Task.FromResult(MessageAction.Acknowledge);
			},
			cts.Token).ConfigureAwait(false);

		await subscriber.DisposeAsync().ConfigureAwait(false);

		// Assert — the message produced to the topic was delivered through the DI-wired consumer.
		received.ShouldNotBeNull();
		received.Source.ShouldBe(topic);
		received.DeliveryId.ShouldBe("di-msg-1");
		received.Body.ToArray().ShouldBe(expectedBody);
	}

	[Fact]
	public async Task ShareThePrefixAndRedeliverInterruptedWork_WithoutReplacingTheConsumer()
	{
		_fixture.DockerAvailable.ShouldBeTrue(
			_fixture.InitializationError ?? "Kafka container must be available — this lock is never skipped.");
		var checks = await KafkaSharedConsumerExercise.RunAsync(_fixture.BootstrapServers, TestContext.Current.CancellationToken)
			.ConfigureAwait(false);
		checks.ShouldBe(59);
	}

	[Fact]
	public async Task ExecuteThePublishedNativeProbe_AgainstTheActualBroker()
	{
		var path = Environment.GetEnvironmentVariable("EXCALIBUR_KAFKA_NATIVE_PROBE");
		Assert.SkipWhen(string.IsNullOrWhiteSpace(path), "Set EXCALIBUR_KAFKA_NATIVE_PROBE to the published native executable to run this explicit gate.");
		File.Exists(path).ShouldBeTrue("The explicitly configured native executable must exist.");
		_fixture.DockerAvailable.ShouldBeTrue(
			_fixture.InitializationError ?? "Kafka container must be available for the configured native gate.");
		var start = new ProcessStartInfo(path!)
		{
			UseShellExecute = false,
			CreateNoWindow = true,
			RedirectStandardOutput = true,
			RedirectStandardError = true,
		};
		start.ArgumentList.Add(_fixture.BootstrapServers);
		using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the native Kafka probe.");
		var output = process.StandardOutput.ReadToEndAsync();
		var error = process.StandardError.ReadToEndAsync();
		using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
		deadline.CancelAfter(TimeSpan.FromMinutes(4));
		try
		{
			await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
		}
		finally
		{
			if (!process.HasExited)
			{
				process.Kill(entireProcessTree: true);
				await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
			}
		}
		var stdout = await output.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
		var stderr = await error.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
		_output.WriteLine(stdout);
		_output.WriteLine(stderr);
		process.ExitCode.ShouldBe(0, $"Native stdout: {stdout}{Environment.NewLine}Native stderr: {stderr}");
		stdout.ShouldContain("PASS Kafka shared consumer NativeAOT: checks=59, dynamicCodeSupported=False");
	}

	private async Task ProduceMessageAsync(string topic, string key, string messageId, byte[] body)
	{
		var config = new ProducerConfig
		{
			BootstrapServers = _fixture.BootstrapServers,
			AllowAutoCreateTopics = true,
		};

		using var producer = new ProducerBuilder<string, byte[]>(config).Build();

		await producer.ProduceAsync(topic, new Message<string, byte[]>
		{
			Key = key,
			Value = body,
			Headers = new Headers { { "message-id", Encoding.UTF8.GetBytes(messageId) } },
		}).ConfigureAwait(false);

		producer.Flush(TimeSpan.FromSeconds(5));
	}
}
