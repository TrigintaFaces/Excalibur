using System.Net;
using System.Net.Http.Json;
using Company.ExcaliburCqrs.Application.Commands;
using Excalibur.EventSourcing;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Shouldly;
using Xunit;

namespace Company.ExcaliburCqrs.Tests.Domain;

[Trait("Category", "Integration")]
[Trait("Component", "EventSourcing")]
[Trait("Pattern", "Regression")]
public sealed class ShippingEndpointShould
{
    [Fact]
    public async Task ReturnReceiptForExistingOrderAnd404ForMissingOrder()
    {
#if (UseRabbitMQ)
        // The RabbitMQ transport opens its connection while the host starts, so this test needs a broker.
        // Start one with the account this test uses:
        //   docker run -p 5672:5672 -e RABBITMQ_DEFAULT_USER=orders -e RABBITMQ_DEFAULT_PASS=orders rabbitmq:4
        using (var probe = new System.Net.Sockets.TcpClient())
        {
            try
            {
                await probe.ConnectAsync("localhost", 5672, TestContext.Current.CancellationToken);
            }
            catch (System.Net.Sockets.SocketException)
            {
                Assert.Skip("No RabbitMQ broker is listening on localhost:5672.");
            }
        }
#endif
#if (UseGooglePubSub)
        // Pub/Sub clients look for this before they look for credentials. Nothing in this test publishes.
        Environment.SetEnvironmentVariable("PUBSUB_EMULATOR_HOST", "localhost:8085");
#endif
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseContentRoot(AppContext.BaseDirectory);
#if (UseRabbitMQ)
            // The host refuses to start without a broker address. Nothing in this test connects to one.
            builder.UseSetting("RabbitMQ:ConnectionString", "amqp://orders:orders@localhost:5672/"); // pragma: allowlist secret
#elif (UseAzureServiceBus)
            // The host refuses to start without a broker address. Nothing in this test connects to one.
            builder.UseSetting("AzureServiceBus:ConnectionString", "Endpoint=sb://localhost;SharedAccessKeyName=local;SharedAccessKey=bG9jYWw=;UseDevelopmentEmulator=true"); // pragma: allowlist secret
#endif
        });
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        var cancellationToken = TestContext.Current.CancellationToken;
        using var create = await client.PostAsJsonAsync("/api/orders", new CreateOrderCommand("product", 1), cancellationToken);
        create.StatusCode.ShouldBe(HttpStatusCode.OK);
        var created = (await create.Content.ReadFromJsonAsync<CreateOrderResult>(cancellationToken)).ShouldNotBeNull();
        using var ship = await client.PostAsync($"/api/orders/{created.OrderId}/ship", null, cancellationToken);
        ship.StatusCode.ShouldBe(HttpStatusCode.OK);
        var receipt = await ship.Content.ReadFromJsonAsync<SaveResult>(cancellationToken);
        receipt.CommittedVersion.ShouldBe(2);
        receipt.SessionToken.ShouldBe(2);
        using var missing = await client.PostAsync($"/api/orders/{Guid.NewGuid()}/ship", null, cancellationToken);
        missing.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }
}
