// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Transport;
using Excalibur.Dispatch.Transport.Kafka;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using Tests.Shared.Fixtures;
using Tests.Shared.Helpers;

using static Excalibur.Dispatch.Integration.Tests.Transport.SignedTransportRoundTrip;

namespace Excalibur.Dispatch.Integration.Tests.Transport.Kafka;

/// <summary>
/// A signed message published through the Kafka bus's default path reaches the handler through the inbound pump,
/// which verifies the signature carried in the record headers.
/// </summary>
[Collection(ContainerCollections.Kafka)]
[Trait(TraitNames.Category, TestCategories.Integration)]
[Trait("Database", "Kafka")]
[Trait(TraitNames.Component, TestComponents.Transport)]
public sealed class KafkaSignedRoundTripShould(KafkaContainerFixture fixture)
{
	/// <summary>
	/// With the default binary CloudEvent attributes the type also travels as <c>ce_type</c>; with them off, the
	/// <c>message-type</c> header is the only carrier of the type, so both settings are exercised.
	/// </summary>
	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task Handle_a_signed_message_sent_through_the_bus_and_refuse_an_unsigned_one(bool publishCloudEventAttributes)
	{
		fixture.DockerAvailable.ShouldBeTrue(fixture.InitializationError ?? "this arm needs Kafka and is never skipped");
		var topic = $"signed-{Guid.NewGuid():N}";
		var name = $"kafka-signed-{Guid.NewGuid():N}";
		var probe = new Probe();
		using var logs = new CapturingLoggerProvider();
		var services = new ServiceCollection().AddSignedRoundTrip(probe);
		_ = services.AddLogging(logging => logging.AddProvider(logs).SetMinimumLevel(LogLevel.Debug));
		_ = services.AddKafkaTransport(name, kafka => kafka
			.BootstrapServers(fixture.BootstrapServers)
			.RequireTls(false)
			.ConfigureConsumer(consumer => consumer
				.GroupId($"grp-{Guid.NewGuid():N}")
				.AutoOffsetReset(KafkaOffsetReset.Earliest)
				.EnableAutoCommit(false))
			.MapTopic<SignedPay>(topic));
		_ = services.AddKafkaDeadLetterQueue(name);
		_ = services.PostConfigure<KafkaOptions>(name, o => o.PublishCloudEventAttributes = publishCloudEventAttributes);
		_ = services.AddTransportInboundPump(name, o => o.MaxDeliveryAttempts = 3);
		await using var provider = services.BuildServiceProvider();

		// Both records are on one partition, read in order: the unsigned one is refused before the signed one.
		await SendUnsignedAsync(provider, name, new SignedPay("unsigned"));
		await SendSignedAsync(provider, name, new SignedPay("p-1"));

		var pump = await StartPumpAsync(provider);
		try
		{
			await WaitUntilAsync(() => !probe.Handled.IsEmpty, TimeSpan.FromSeconds(60));
		}
		finally
		{
			await StopPumpAsync(pump);
		}

		probe.Handled.ToArray().ShouldBe(["p-1"],
			"the signed message verifies from its headers; the unsigned one is refused" + Environment.NewLine
			+ string.Join(Environment.NewLine, logs.Entries.Select(entry =>
				$"{entry.Level} {entry.CategoryName} [{entry.EventId}]: {entry.Message} {entry.Exception}")));
	}
}
