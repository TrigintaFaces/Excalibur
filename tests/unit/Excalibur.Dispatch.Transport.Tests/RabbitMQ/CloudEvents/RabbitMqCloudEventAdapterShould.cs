// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

#pragma warning disable IL2026 // RequiresUnreferencedCode
#pragma warning disable IL3050 // RequiresDynamicCode

using Excalibur.Dispatch.Transport.Tests.CloudEvents;
using CloudNative.CloudEvents;

using Excalibur.Dispatch.CloudEvents;
using Excalibur.Dispatch.Options.CloudEvents;
using Excalibur.Dispatch.Transport.RabbitMQ;

using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Dispatch.Transport.Tests.RabbitMQ.CloudEvents;

[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Transport)]
public sealed class RabbitMqCloudEventAdapterShould
{
	private readonly RabbitMqCloudEventAdapter _adapter;

	public RabbitMqCloudEventAdapterShould()
	{
		var options = Microsoft.Extensions.Options.Options.Create(new CloudEventOptions
		{
			DefaultSource = new Uri("https://test.excalibur.io"),
			DefaultMode = CloudEventMode.Structured,
			DispatchExtensionPrefix = "dispatch",
		});

		_adapter = new RabbitMqCloudEventAdapter(
			options,
			TestCloudEventSerializers.Reflection,
			Microsoft.Extensions.Options.Options.Create(new RabbitMqCloudEventOptions()),
			NullLogger<RabbitMqCloudEventAdapter>.Instance);
	}

	[Fact]
	public void ThrowWhenOptionsIsNull()
	{
		Should.Throw<ArgumentNullException>(() =>
			new RabbitMqCloudEventAdapter(
				null!,
				TestCloudEventSerializers.Reflection,
				Microsoft.Extensions.Options.Options.Create(new RabbitMqCloudEventOptions()),
				NullLogger<RabbitMqCloudEventAdapter>.Instance));
	}

	[Fact]
	public async Task WriteBinaryCloudEventHeaders()
	{
		// Arrange
		var cloudEvent = new CloudEvent(CloudEventsSpecVersion.V1_0)
		{
			Type = "orders.shipped",
			Source = new Uri("https://source.excalibur.io"),
			Id = "event-1",
			Data = "payload",
			DataContentType = "text/plain",
		};
		cloudEvent["attempt"] = "2";

		// Act
		var transport = await _adapter.ToTransportMessageAsync(cloudEvent, CloudEventMode.Binary, CancellationToken.None);

		// Assert
		transport.properties.Headers.ShouldContainKey("ce-specversion");
		transport.properties.Headers.ShouldContainKey("ce-id");
		transport.properties.Headers.ShouldContainKey("ce-attempt");
	}

	[Fact]
	public async Task WriteTimeoutHeaderFromTimeoutAttribute()
	{
		// Arrange
		var cloudEvent = new CloudEvent(CloudEventsSpecVersion.V1_0)
		{
			Type = "orders.shipped",
			Source = new Uri("https://source.excalibur.io"),
			Id = "event-2",
			Data = "payload",
		};
		cloudEvent["timeout"] = "2026-02-21T12:00:00Z";

		// Act
		var transport = await _adapter.ToTransportMessageAsync(cloudEvent, CloudEventMode.Binary, CancellationToken.None);

		// Assert
		transport.properties.Headers.ShouldContainKey("ce-timeout");
		transport.properties.Headers["ce-timeout"]?.ToString().ShouldBe("2026-02-21T12:00:00Z");
	}
}

#pragma warning restore IL2026
#pragma warning restore IL3050
