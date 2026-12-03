// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Net.Http.Json;

using Excalibur.Dispatch.Transport;

using Microsoft.Extensions.DependencyInjection;

using Tests.Shared.Fixtures;

using static Excalibur.Dispatch.Integration.Tests.Transport.SignedTransportRoundTrip;

namespace Excalibur.Dispatch.Integration.Tests.Transport.RabbitMQ;

/// <summary>
/// A signed message published through the RabbitMQ bus's default path reaches the handler through the inbound
/// pump, which verifies the signature carried in the message headers.
/// </summary>
[Collection(ContainerCollections.RabbitMQ)]
[Trait(TraitNames.Category, TestCategories.Integration)]
[Trait("Database", "RabbitMQ")]
[Trait(TraitNames.Component, TestComponents.Transport)]
public sealed class RabbitMqSignedRoundTripShould(RabbitMqContainerFixture fixture)
{
	private const string User = "signed-round-trip";
	private static readonly string Password = Guid.NewGuid().ToString("N");
	private static readonly SemaphoreSlim UserGate = new(1, 1);
	private static bool _userCreated;

	[Fact]
	public async Task Handle_a_signed_message_sent_through_the_bus_and_refuse_an_unsigned_one()
	{
		fixture.DockerAvailable.ShouldBeTrue(fixture.InitializationError ?? "this arm needs RabbitMQ and is never skipped");
		await EnsureUserAsync();
		var id = Guid.NewGuid().ToString("N");
		var name = $"rabbit-signed-{id}";
		var probe = new Probe();
		var services = new ServiceCollection().AddSignedRoundTrip(probe);

		// One transport both sends to its exchange and reads the queue bound to it.
		_ = services.AddRabbitMQTransport(name, rabbit => rabbit
			.ConnectionString(ConnectionString())
			.RequireTls(false)
			.ConfigureExchange(e => e.Name($"signed-{id}").Type(global::Excalibur.Dispatch.Transport.RabbitMQ.RabbitMQExchangeType.Fanout))
			.ConfigureQueue(q => q.Name($"signed-{id}"))
			.ConfigureDeadLetter(d => d.Exchange($"signed-{id}.dlx").RoutingKey("dead")));
		_ = services.AddTransportInboundPump(name, o => o.MaxDeliveryAttempts = 3);
		await using var provider = services.BuildServiceProvider();

		// The transport declares its topology on the first publish, so both are sent before the pump starts; one
		// handler then reads them in order, and the unsigned copy is refused before the signed one is handled.
		await SendUnsignedAsync(provider, name, new SignedPay("unsigned"));
		await SendSignedAsync(provider, name, new SignedPay("p-1"));

		var pump = await StartPumpAsync(provider);
		try
		{
			await WaitUntilAsync(() => !probe.Handled.IsEmpty, TimeSpan.FromSeconds(30));
		}
		finally
		{
			await StopPumpAsync(pump);
		}

		probe.Handled.ToArray().ShouldBe(["p-1"], "the signed message verifies from its headers; the unsigned one is refused");
	}

	private async Task EnsureUserAsync()
	{
		await UserGate.WaitAsync();
		try
		{
			if (_userCreated)
			{
				return;
			}

			using var http = new HttpClient { BaseAddress = new Uri(fixture.ManagementUrl) };
			http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
				"Basic",
				Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(
					$"{RabbitMqContainerFixture.DefaultUsername}:{RabbitMqContainerFixture.DefaultPassword}")));
			using var user = await http.PutAsJsonAsync($"/api/users/{User}", new { password = Password, tags = string.Empty });
			_ = user.EnsureSuccessStatusCode();
			using var permissions = await http.PutAsJsonAsync(
				$"/api/permissions/%2F/{User}", new { configure = ".*", write = ".*", read = ".*" });
			_ = permissions.EnsureSuccessStatusCode();
			_userCreated = true;
		}
		finally
		{
			_ = UserGate.Release();
		}
	}

	private string ConnectionString() =>
		new UriBuilder(fixture.ConnectionString) { UserName = User, Password = Password }.Uri.ToString();
}
