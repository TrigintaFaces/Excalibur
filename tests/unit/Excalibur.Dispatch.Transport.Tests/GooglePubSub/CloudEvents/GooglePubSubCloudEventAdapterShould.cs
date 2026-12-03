// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

#pragma warning disable IL2026 // RequiresUnreferencedCode
#pragma warning disable IL3050 // RequiresDynamicCode

using Excalibur.Dispatch.Transport.Tests.CloudEvents;
using CloudNative.CloudEvents;

using Excalibur.Dispatch.CloudEvents;
using Excalibur.Dispatch.Options.CloudEvents;
using Excalibur.Dispatch.Transport.Google;

using Google.Cloud.PubSub.V1;

using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Dispatch.Transport.Tests.GooglePubSub.CloudEvents;

[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Transport)]
public sealed class GooglePubSubCloudEventAdapterShould
{
	[Fact]
	public void ThrowWhenOptionsIsNull()
	{
		Should.Throw<ArgumentNullException>(() =>
			new GooglePubSubCloudEventAdapter(
				null!,
				TestCloudEventSerializers.Reflection,
				new GooglePubSubCloudEventOptions(),
				NullLogger<GooglePubSubCloudEventAdapter>.Instance));
	}

	[Fact]
	public void ThrowWhenPubSubOptionsIsNull()
	{
		Should.Throw<ArgumentNullException>(() =>
			new GooglePubSubCloudEventAdapter(
				Microsoft.Extensions.Options.Options.Create(new CloudEventOptions()),
				TestCloudEventSerializers.Reflection,
				null!,
				NullLogger<GooglePubSubCloudEventAdapter>.Instance));
	}

	[Fact]
	public void ThrowWhenLoggerIsNull()
	{
		Should.Throw<ArgumentNullException>(() =>
			new GooglePubSubCloudEventAdapter(
				Microsoft.Extensions.Options.Options.Create(new CloudEventOptions()),
				TestCloudEventSerializers.Reflection,
				new GooglePubSubCloudEventOptions(),
				null!));
	}

	[Fact]
	public async Task WriteStructuredContentTypeAttribute()
	{
		var adapter = CreateAdapter();
		var cloudEvent = new CloudEvent(CloudEventsSpecVersion.V1_0)
		{
			Type = "orders.created",
			Source = new Uri("https://source.excalibur.io"),
			Id = "evt-structured-1",
			Data = new { orderId = "A-1" },
			DataContentType = "application/json",
		};

		var message = await adapter.ToTransportMessageAsync(cloudEvent, CloudEventMode.Structured, CancellationToken.None);

		message.Attributes.ShouldContainKey("content-type");
		message.Attributes["content-type"].ShouldContain("cloudevents");
	}

	[Fact]
	public async Task WriteBinaryModeAndDispatchAttributes()
	{
		var adapter = CreateAdapter();
		var cloudEvent = new CloudEvent(CloudEventsSpecVersion.V1_0)
		{
			Type = "orders.shipped",
			Source = new Uri("https://source.excalibur.io"),
			Id = "evt-binary-1",
			Data = "payload",
			DataContentType = "text/plain",
		};
		cloudEvent["correlationid"] = "corr-42";
		cloudEvent["attempt"] = "2";

		var message = await adapter.ToTransportMessageAsync(cloudEvent, CloudEventMode.Binary, CancellationToken.None);

		message.Attributes.ShouldContainKey("ce-specversion");
		message.Attributes.ShouldContainKey("ce-type");
		message.Attributes.ShouldContainKey("ce-source");
		message.Attributes.ShouldContainKey("ce-id");
		message.Attributes.ShouldContainKey("ce-attempt");
		message.Attributes.ShouldContainKey("dispatch-correlationid");
	}

	[Fact]
	public async Task SetOrderingKeyFromPartitionKeyWhenEnabled()
	{
		var adapter = CreateAdapter(pubSubOptions: new GooglePubSubCloudEventOptions { UseOrderingKeys = true });
		var cloudEvent = new CloudEvent(CloudEventsSpecVersion.V1_0)
		{
			Type = "orders.partitioned",
			Source = new Uri("https://source.excalibur.io"),
			Id = "evt-binary-2",
			Data = "payload",
		};
		cloudEvent["partitionkey"] = "order-123";

		var message = await adapter.ToTransportMessageAsync(cloudEvent, CloudEventMode.Binary, CancellationToken.None);

		message.OrderingKey.ShouldBe("order-123");
	}

	private static GooglePubSubCloudEventAdapter CreateAdapter(GooglePubSubCloudEventOptions? pubSubOptions = null)
	{
		var options = Microsoft.Extensions.Options.Options.Create(new CloudEventOptions
		{
			DefaultSource = new Uri("https://default.excalibur.io"),
			DefaultMode = CloudEventMode.Structured,
			DispatchExtensionPrefix = "dispatch",
		});

		return new GooglePubSubCloudEventAdapter(
			options,
			TestCloudEventSerializers.Reflection,
			pubSubOptions ?? new GooglePubSubCloudEventOptions(),
			NullLogger<GooglePubSubCloudEventAdapter>.Instance);
	}
}

#pragma warning restore IL2026
#pragma warning restore IL3050
