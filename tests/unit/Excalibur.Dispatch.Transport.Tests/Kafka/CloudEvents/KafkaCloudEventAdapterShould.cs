// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

#pragma warning disable IL2026 // RequiresUnreferencedCode
#pragma warning disable IL3050 // RequiresDynamicCode

using Excalibur.Dispatch.Transport.Tests.CloudEvents;
using System.Text;

using CloudNative.CloudEvents;

using Excalibur.Dispatch.CloudEvents;
using Excalibur.Dispatch.Options.CloudEvents;
using Excalibur.Dispatch.Transport.Kafka;

using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Dispatch.Transport.Tests.Kafka.CloudEvents;

[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Transport)]
public sealed class KafkaCloudEventAdapterShould
{
	private readonly KafkaCloudEventAdapter _adapter;

	public KafkaCloudEventAdapterShould()
	{
		var options = Microsoft.Extensions.Options.Options.Create(new CloudEventOptions
		{
			DefaultSource = new Uri("https://test.excalibur.io"),
			DefaultMode = CloudEventMode.Structured,
			DispatchExtensionPrefix = "dispatch",
		});

		_adapter = new KafkaCloudEventAdapter(
			options,
			TestCloudEventSerializers.Reflection,
			new KafkaCloudEventOptions { PartitioningStrategy = KafkaPartitioningStrategy.CorrelationId },
			NullLogger<KafkaCloudEventAdapter>.Instance);
	}

	[Fact]
	public void ThrowWhenOptionsIsNull()
	{
		Should.Throw<ArgumentNullException>(() =>
			new KafkaCloudEventAdapter(
				null!,
				TestCloudEventSerializers.Reflection,
				new KafkaCloudEventOptions(),
				NullLogger<KafkaCloudEventAdapter>.Instance));
	}

	[Fact]
	public async Task WriteBinaryModeHeadersForCoreAndExtensionAttributes()
	{
		// Arrange
		var cloudEvent = new CloudEvent(CloudEventsSpecVersion.V1_0)
		{
			Type = "orders.created",
			Source = new Uri("https://source.excalibur.io"),
			Id = "event-1",
			Data = "payload",
			DataContentType = "text/plain",
		};
		cloudEvent["attempt"] = "2";

		// Act
		var message = await _adapter.ToTransportMessageAsync(cloudEvent, CloudEventMode.Binary, CancellationToken.None);

		// Assert
		message.Headers.TryGetLastBytes("ce_specversion", out _).ShouldBeTrue();
		message.Headers.TryGetLastBytes("ce_id", out _).ShouldBeTrue();
		message.Headers.TryGetLastBytes("ce_attempt", out var attemptBytes).ShouldBeTrue();
		Encoding.UTF8.GetString(attemptBytes!).ShouldBe("2");
	}

	[Fact]
	public async Task UseCorrelationIdAsPartitionKeyWhenConfigured()
	{
		// Arrange
		var cloudEvent = new CloudEvent(CloudEventsSpecVersion.V1_0)
		{
			Type = "orders.created",
			Source = new Uri("https://source.excalibur.io"),
			Id = "event-2",
			Data = "payload",
		};
		cloudEvent["correlationid"] = "corr-123";

		// Act
		var message = await _adapter.ToTransportMessageAsync(cloudEvent, CloudEventMode.Binary, CancellationToken.None);

		// Assert
		message.Key.ShouldBe("corr-123");
	}
}

#pragma warning restore IL2026
#pragma warning restore IL3050
