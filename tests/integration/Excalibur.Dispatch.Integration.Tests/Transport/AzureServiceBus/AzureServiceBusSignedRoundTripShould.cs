// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Transport;

using Microsoft.Extensions.DependencyInjection;

using Tests.Shared.Fixtures;

using static Excalibur.Dispatch.Integration.Tests.Transport.SignedTransportRoundTrip;

namespace Excalibur.Dispatch.Integration.Tests.Transport.AzureServiceBus;

/// <summary>
/// A signed message published through the Service Bus bus's default path reaches the handler through the inbound
/// pump, which verifies the signature carried in the application properties.
/// </summary>
[Collection(ContainerCollections.AzureServiceBus)]
[Trait(TraitNames.Category, TestCategories.Integration)]
[Trait("Database", "AzureServiceBus")]
[Trait(TraitNames.Component, TestComponents.Transport)]
public sealed class AzureServiceBusSignedRoundTripShould(AzureServiceBusContainerFixture fixture)
{
	// Declared in the emulator configuration; this class is its only user.
	private const string Queue = "signed-round-trip-queue";

	[Fact]
	public async Task Handle_a_signed_message_sent_through_the_bus_and_refuse_an_unsigned_one()
	{
		fixture.EnsureAvailable();
		var name = $"asb-signed-{Guid.NewGuid():N}";
		var probe = new Probe();
		var services = new ServiceCollection().AddSignedRoundTrip(probe);
		_ = services.AddAzureServiceBusTransport(name, sb => sb
			.ConnectionString(fixture.ConnectionString)
			.ConfigureSender(s => s.DefaultEntityName = Queue)
			.ConfigureProcessor(p => p.DefaultEntityName = Queue));
		_ = services.AddTransportInboundPump(name, o => o.MaxDeliveryAttempts = 3);
		await using var provider = services.BuildServiceProvider();

		var pump = await StartPumpAsync(provider);
		try
		{
			// Read in order by one handler: the unsigned copy is refused before the signed one is handled.
			await SendUnsignedAsync(provider, name, new SignedPay("unsigned"));
			await SendSignedAsync(provider, name, new SignedPay("p-1"));
			await WaitUntilAsync(() => !probe.Handled.IsEmpty, TimeSpan.FromSeconds(60));
		}
		finally
		{
			await StopPumpAsync(pump);
		}

		probe.Handled.ToArray().ShouldBe(["p-1"], "the signed message verifies from its application properties; the unsigned one is refused");
	}
}
