// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Amazon.SQS.Model;

using Excalibur.Dispatch.Transport.Aws;

namespace Excalibur.Dispatch.Transport.Tests.AwsSqs.Channels;

[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Transport)]
public sealed class SqsChannelServiceCollectionExtensionsShould
{
	[Fact]
	public void RegisterChannelAdapter()
	{
		// Arrange
		var services = new ServiceCollection();

		// Act
		var result = services.AddSqsChannelAdapter(opts =>
		{
			opts.QueueUrl = new Uri("https://sqs.us-east-1.amazonaws.com/123456789/my-queue");
			opts.ConcurrentPollers = 5;
		});

		// Assert
		result.ShouldBeSameAs(services);
		services.Count.ShouldBeGreaterThan(0);
	}

	[Fact]
	public void RegisterBatchProcessor()
	{
		// Arrange
		var services = new ServiceCollection();

		// Act
		var result = services.AddSqsBatchProcessor(opts =>
		{
			opts.QueueUrl = new Uri("https://sqs.us-east-1.amazonaws.com/123456789/my-queue");
			opts.MaxConcurrentReceiveBatches = 5;
		});

		// Assert
		result.ShouldBeSameAs(services);
		services.Count.ShouldBeGreaterThan(0);
	}

	[Fact]
	public void RegisterLongPollingReceiver()
	{
		// Arrange
		var services = new ServiceCollection();

		// Act
		var result = services.AddSqsLongPollingReceiver(opts =>
		{
			opts.QueueUrl = new Uri("https://sqs.us-east-1.amazonaws.com/123456789/my-queue");
		});

		// Assert
		result.ShouldBeSameAs(services);
		services.Count.ShouldBeGreaterThan(0);
	}
}
