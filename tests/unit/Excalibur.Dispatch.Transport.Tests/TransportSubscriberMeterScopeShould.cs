// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.Metrics;

using Amazon.SQS;

using Azure.Messaging.EventGrid;

using Excalibur.Dispatch.Transport.Diagnostics;

using RabbitMQ.Client;

namespace Excalibur.Dispatch.Transport.Tests;

/// <summary>
/// The telemetry meter a transport registration builds for its keyed subscriber or sender comes from the
/// container's <see cref="IMeterFactory"/>, never from a process-wide <c>new Meter</c>. A meter built
/// outside the factory is visible to every <see cref="MeterListener"/> in the process, so two hosts in one
/// process (or a per-container test listener) see each other's measurements.
/// </summary>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Transport)]
public sealed class TransportSubscriberMeterScopeShould
{

	[Fact]
	public void Build_the_Kafka_OpenTelemetry_meter_from_the_containers_factory()
	{
		var services = new ServiceCollection();
		_ = services.AddKafkaOtelMetrics();
		using var provider = services.BuildServiceProvider();

		var metrics = provider.GetRequiredService<Excalibur.Dispatch.Transport.Kafka.KafkaOtelMetrics>();

		var factory = provider.GetService<IMeterFactory>();
		factory.ShouldNotBeNull("the registration must register the container's meter factory");
		metrics.Meter.Scope.ShouldBeSameAs(factory);
	}

	[Fact]
	public async Task Build_the_AWS_SQS_subscriber_meter_from_the_containers_factory()
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddKeyedSingleton("meter-scope-sqs", A.Fake<IAmazonSQS>());
		_ = services.AddAwsSqsTransport("meter-scope-sqs", transport => transport.UseRegion("us-east-1"));

		await AssertResolvedMeterIsContainerScopedAsync(services, sp => sp.GetRequiredKeyedService<ITransportSubscriber>("meter-scope-sqs"), "meter-scope-sqs");
	}

	[Fact]
	public async Task Build_the_Event_Grid_sender_meter_from_the_containers_factory()
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddSingleton(new EventGridPublisherClient(new Uri("https://topic.example"), new global::Azure.AzureKeyCredential("k")));
		_ = services.AddEventGridTransport(options =>
		{
			options.TopicEndpoint = "https://topic.example";
			options.AccessKey = "k";
		});

		await AssertResolvedMeterIsContainerScopedAsync(
			services, sp => sp.GetRequiredKeyedService<ITransportSender>("eventgrid"), "eventgrid");
	}

	[Fact]
	public async Task Still_build_the_RabbitMQ_subscriber_meter_from_the_containers_factory()
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddKeyedSingleton("meter-scope-rabbit" + ":subscriber-qos", A.Fake<IChannel>());
		_ = services.AddRabbitMQTransport("meter-scope-rabbit", rmq => rmq.HostName("localhost").Credentials("guest", "guest"));

		await AssertResolvedMeterIsContainerScopedAsync(services, sp => sp.GetRequiredKeyedService<ITransportSubscriber>("meter-scope-rabbit"), "meter-scope-rabbit");
	}

	private static async Task AssertResolvedMeterIsContainerScopedAsync(
		ServiceCollection services, Func<IServiceProvider, object> resolve, string transportName)
	{
		var meterName = TransportTelemetryConstants.MeterName(transportName);
		var meters = new List<Meter>();
		using var listener = new MeterListener();
		listener.InstrumentPublished = (instrument, _) =>
		{
			if (instrument.Meter.Name == meterName)
			{
				lock (meters) { meters.Add(instrument.Meter); }
			}
		};
		listener.Start();

		await using var provider = services.BuildServiceProvider();
		_ = resolve(provider);

		var factory = provider.GetService<IMeterFactory>();
		factory.ShouldNotBeNull("the registration must register the container's meter factory");
		lock (meters)
		{
			meters.ShouldNotBeEmpty("resolving the component must publish its telemetry instruments");
			meters.ShouldAllBe(m => ReferenceEquals(m.Scope, factory));
		}
	}
}
