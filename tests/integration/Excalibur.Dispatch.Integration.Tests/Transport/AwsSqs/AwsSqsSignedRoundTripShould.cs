// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Amazon.SQS;
using Amazon.SQS.Model;

using Excalibur.Dispatch.Features;
using Excalibur.Dispatch.Transport;

using Microsoft.Extensions.DependencyInjection;

using Tests.Shared.Fixtures;

using static Excalibur.Dispatch.Integration.Tests.Transport.SignedTransportRoundTrip;

namespace Excalibur.Dispatch.Integration.Tests.Transport.AwsSqs;

/// <summary>
/// A signed message published through the SQS bus's default path reaches the handler through the inbound pump,
/// which verifies the signature carried in the message attributes; and a signed send with the framework's usual
/// context attributes stays within the ten attributes SQS allows.
/// </summary>
[Collection(ContainerCollections.AwsSqs)]
[Trait(TraitNames.Category, TestCategories.Integration)]
[Trait("Database", "AwsSqs")]
[Trait(TraitNames.Component, TestComponents.Transport)]
public sealed class AwsSqsSignedRoundTripShould(AwsSqsContainerFixture fixture)
{
	[Fact]
	public async Task Handle_a_signed_message_sent_through_the_bus_and_refuse_an_unsigned_one()
	{
		fixture.DockerAvailable.ShouldBeTrue("this arm needs LocalStack and is never skipped");
		var (queueUrl, dlqArn) = await CreateQueueAsync();
		var probe = new Probe();
		var services = new ServiceCollection().AddSignedRoundTrip(probe);
		AddTransport(services, queueUrl, dlqArn);
		_ = services.AddTransportInboundPump(queueUrl, o => o.MaxDeliveryAttempts = 3);
		await using var provider = services.BuildServiceProvider();

		var pump = await StartPumpAsync(provider);
		try
		{
			// Read in order by one handler: the unsigned copy is refused before the signed one is handled.
			await SendUnsignedAsync(provider, queueUrl, new SignedPay("unsigned"));
			await SendSignedAsync(provider, queueUrl, new SignedPay("p-1"));
			await WaitUntilAsync(() => !probe.Handled.IsEmpty, TimeSpan.FromSeconds(60));
		}
		finally
		{
			await StopPumpAsync(pump);
		}

		probe.Handled.ToArray().ShouldBe(["p-1"], "the signed message verifies from its attributes; the unsigned one is refused");
	}

	[Fact]
	public async Task Keep_a_signed_send_with_the_usual_context_within_the_attribute_limit()
	{
		fixture.DockerAvailable.ShouldBeTrue("this arm needs LocalStack and is never skipped");
		var (queueUrl, dlqArn) = await CreateQueueAsync();
		var services = new ServiceCollection().AddSignedRoundTrip(new Probe());
		AddTransport(services, queueUrl, dlqArn);
		await using var provider = services.BuildServiceProvider();

		await SendSignedAsync(provider, queueUrl, new SignedPay("p-2"), static context =>
		{
			context.CorrelationId = Guid.NewGuid().ToString("N");
			context.CausationId = Guid.NewGuid().ToString("N");
			context.GetOrCreateIdentityFeature().TenantId = "tenant-a";
			context.GetOrCreateIdentityFeature().TraceParent = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01";
			context.GetOrCreateIdentityFeature().UserId = "user-1";
			context.SetMessageType(MessageNameHelper.GetDeclaredName(typeof(SignedPay)));
			context.SetContentType("application/json");
		});

		var received = await fixture.SqsClient.ReceiveMessageAsync(new ReceiveMessageRequest
		{
			QueueUrl = queueUrl,
			MessageAttributeNames = ["All"],
			WaitTimeSeconds = 5,
		});
		var attributes = received.Messages.ShouldHaveSingleItem().MessageAttributes;
		attributes.Count.ShouldBeLessThanOrEqualTo(10, string.Join(", ", attributes.Keys));
		attributes.ShouldContainKey("dispatch-items");
	}

	private void AddTransport(IServiceCollection services, string queueUrl, string dlqArn)
	{
		_ = services.AddKeyedSingleton<IAmazonSQS>(queueUrl, fixture.SqsClient);
		_ = services.AddAwsSqsTransport(queueUrl, sqs => sqs.MapQueue<SignedPay>(queueUrl).ConfigureQueue(queue => queue
			.ReceiveWaitTimeSeconds(1)
			.DeadLetterQueue(dlq => dlq.QueueArn(dlqArn).MaxReceiveCount(10))));
	}

	private async Task<(string QueueUrl, string DlqArn)> CreateQueueAsync()
	{
		var dlqUrl = (await fixture.SqsClient.CreateQueueAsync($"signed-dlq-{Guid.NewGuid():N}")).QueueUrl;
		var dlqArn = (await fixture.SqsClient.GetQueueAttributesAsync(dlqUrl, ["QueueArn"])).QueueARN;
		var queueUrl = (await fixture.SqsClient.CreateQueueAsync($"signed-{Guid.NewGuid():N}")).QueueUrl;
		return (queueUrl, dlqArn);
	}
}
