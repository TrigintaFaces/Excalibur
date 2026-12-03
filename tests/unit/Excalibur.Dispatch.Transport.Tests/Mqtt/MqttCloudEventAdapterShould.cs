// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Transport.Tests.CloudEvents;
using CloudNative.CloudEvents;

using Excalibur.Dispatch.CloudEvents;
using Excalibur.Dispatch.Options.CloudEvents;
using Excalibur.Dispatch.Transport.Mqtt;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using MQTTnet;

namespace Excalibur.Dispatch.Transport.Tests.Mqtt;

/// <summary>
/// Proves <see cref="MqttCloudEventAdapter"/> encodes a CloudEvent onto the real MQTTnet wire type
/// (<see cref="MqttApplicationMessage"/>) in both modes the CNCF CloudEvents spec defines -- structured
/// and binary. Encode only: the adapter has no decode half, and the receive path is covered by the
/// transport decoder's own tests and the MQTT conformance suite. No broker involved.
/// </summary>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Transport)]
public sealed class MqttCloudEventAdapterShould
{
	private readonly MqttCloudEventAdapter _adapter = new(
		Microsoft.Extensions.Options.Options.Create(new CloudEventOptions()), TestCloudEventSerializers.Reflection,
		NullLogger<MqttCloudEventAdapter>.Instance);

	[Fact]
	public async Task Encode_BinaryMode_WritesCoreAttributesAsUserProperties()
	{
		var original = new CloudEvent(CloudEventsSpecVersion.V1_0)
		{
			Type = "com.excalibur.test.v1",
			Source = new Uri("urn:test:mqtt"),
			Id = Guid.NewGuid().ToString(),
			Time = DateTimeOffset.UtcNow,
			DataContentType = "application/json",
			Subject = "test-subject",
			Data = "{\"value\":42}"u8.ToArray(),
		};

		var wireMessage = await _adapter.ToTransportMessageAsync(original, CloudEventMode.Binary, CancellationToken.None);

		// Binary mode puts CE attributes on MQTT v5 user properties, not the payload.
		wireMessage.UserProperties.ShouldNotBeNull();
		wireMessage.UserProperties!.ShouldContain(p => p.Name == "type" && p.Value == original.Type);
		wireMessage.UserProperties!.ShouldContain(p => p.Name == "id" && p.Value == original.Id);
		wireMessage.UserProperties!.ShouldContain(p => p.Name == "specversion");
	}

	[Fact]
	public async Task Encode_StructuredMode_WritesTheEnvelopeAsThePayload()
	{
		var original = new CloudEvent(CloudEventsSpecVersion.V1_0)
		{
			Type = "com.excalibur.test.structured.v1",
			Source = new Uri("urn:test:mqtt"),
			Id = Guid.NewGuid().ToString(),
			DataContentType = "application/json",
		};

		var wireMessage = await _adapter.ToTransportMessageAsync(original, CloudEventMode.Structured, CancellationToken.None);

		wireMessage.ContentType.ShouldBe("application/cloudevents+json");
		wireMessage.Payload.Length.ShouldBeGreaterThan(0);
	}

	[Fact]
	public async Task Encode_BinaryMode_CarriesExtensionAttributesUnprefixed()
	{
		var original = new CloudEvent(CloudEventsSpecVersion.V1_0)
		{
			Type = "com.excalibur.test.ext.v1",
			Source = new Uri("urn:test:mqtt"),
			Id = Guid.NewGuid().ToString(),
			DataContentType = "application/json",
		};
		original["tenantid"] = "acme";

		var wireMessage = await _adapter.ToTransportMessageAsync(original, CloudEventMode.Binary, CancellationToken.None);

		// The MQTT binding gives extensions no prefix either -- the name goes on the wire unchanged.
		wireMessage.UserProperties!.ShouldContain(p => p.Name == "tenantid" && p.Value == "acme");
		wireMessage.UserProperties!.ShouldNotContain(p => p.Name.StartsWith("ce-", StringComparison.Ordinal));
	}
}
