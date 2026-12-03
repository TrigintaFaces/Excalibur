// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

#pragma warning disable IL2026 // RequiresUnreferencedCode
#pragma warning disable IL3050 // RequiresDynamicCode

using Excalibur.Dispatch.Transport.Tests.CloudEvents;
using Amazon.SimpleNotificationService.Model;

using CloudNative.CloudEvents;

using Excalibur.Dispatch.CloudEvents;
using Excalibur.Dispatch.Options.CloudEvents;
using Excalibur.Dispatch.Transport.Aws;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Excalibur.Dispatch.Transport.Tests.AwsSqs.CloudEvents;

[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Transport)]
public sealed class AwsSnsCloudEventAdapterShould
{
	private readonly AwsSnsCloudEventAdapter _adapter;

	public AwsSnsCloudEventAdapterShould()
	{
		var options = Microsoft.Extensions.Options.Options.Create(new CloudEventOptions
		{
			DefaultSource = new Uri("https://test.excalibur.io"),
			DefaultMode = CloudEventMode.Structured,
		});

		_adapter = new AwsSnsCloudEventAdapter(
			options,
			TestCloudEventSerializers.Reflection,
			NullLogger<AwsSnsCloudEventAdapter>.Instance);
	}

	[Fact]
	public void ThrowWhenOptionsIsNull()
	{
		Should.Throw<ArgumentNullException>(() =>
			new AwsSnsCloudEventAdapter(
				null!, TestCloudEventSerializers.Reflection, NullLogger<AwsSnsCloudEventAdapter>.Instance));
	}

	[Fact]
	public void ThrowWhenLoggerIsNull()
	{
		var options = Microsoft.Extensions.Options.Options.Create(new CloudEventOptions());

		Should.Throw<ArgumentNullException>(() =>
			new AwsSnsCloudEventAdapter(options, TestCloudEventSerializers.Reflection, null!));
	}

	[Fact]
	public void ExposeOptions()
	{
		_adapter.Options.ShouldNotBeNull();
		_adapter.Options.DefaultSource.ShouldNotBeNull();
		_adapter.Options.DefaultSource.Host.ShouldBe("test.excalibur.io");
	}

	[Fact]
	public async Task ConvertCloudEventToStructuredSnsMessage()
	{
		// Arrange
		var cloudEvent = new CloudEvent
		{
			Type = "test.event",
			Source = new Uri("https://source.example.com"),
			Id = "test-id-1",
			Data = "test data",
			DataContentType = "text/plain",
		};

		// Act
		var request = await _adapter.ToTransportMessageAsync(
			cloudEvent, CloudEventMode.Structured, CancellationToken.None);

		// Assert
		request.ShouldNotBeNull();
		request.Message.ShouldNotBeNullOrWhiteSpace();
		request.MessageAttributes.ShouldContainKey("contentType");
		request.MessageAttributes["contentType"].StringValue
			.ShouldContain("cloudevents");
	}

	[Fact]
	public async Task ConvertCloudEventToBinarySnsMessage()
	{
		// Arrange
		var cloudEvent = new CloudEvent
		{
			Type = "test.event",
			Source = new Uri("https://source.example.com"),
			Id = "test-id-2",
			Data = "binary test data",
			DataContentType = "text/plain",
		};

		// Act
		var request = await _adapter.ToTransportMessageAsync(
			cloudEvent, CloudEventMode.Binary, CancellationToken.None);

		// Assert
		request.ShouldNotBeNull();
		request.MessageAttributes.ShouldContainKey("ce-specversion");
		request.MessageAttributes.ShouldContainKey("ce-type");
		request.MessageAttributes.ShouldContainKey("ce-source");
		request.MessageAttributes.ShouldContainKey("ce-id");
	}

	[Fact]
	public async Task ThrowForUnsupportedMode()
	{
		// Arrange
		var cloudEvent = new CloudEvent
		{
			Type = "test.event",
			Source = new Uri("https://source.example.com"),
			Id = "test-id-3",
		};

		// Act & Assert
		await Should.ThrowAsync<NotSupportedException>(
			() => _adapter.ToTransportMessageAsync(
				cloudEvent, (CloudEventMode)99, CancellationToken.None));
	}

	[Fact]
	public async Task ThrowWhenCloudEventIsNull()
	{
		await Should.ThrowAsync<ArgumentNullException>(
			() => _adapter.ToTransportMessageAsync(
				null!, CloudEventMode.Structured, CancellationToken.None));
	}
}

#pragma warning restore IL2026
#pragma warning restore IL3050
