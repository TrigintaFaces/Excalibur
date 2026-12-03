// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

// A Native AOT web application that maps Dispatch endpoints through the registration helpers that are safe
// without reflection, serves them on a loopback port, and calls each one over HTTP. It refuses to report a
// result where dynamic code is available, because a run under the just-in-time compiler takes the reflective
// branch and proves nothing about the published path.

using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Serialization;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery.Handlers;
using Excalibur.Dispatch.Hosting.AspNetCore;

using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;

namespace EndpointRegistrationAotProbe;

internal static class Program
{
    private static int _checks;

    public static async Task<int> Main()
    {
        if (RuntimeFeature.IsDynamicCodeSupported)
        {
            Console.WriteLine("REFUSED: dynamic code is available; publish as Native AOT and run the native executable.");
            return 2;
        }

        HandlerInvokerRegistry.RegisterInvoker<CreateOrderHandler, CreateOrder, OrderCreated>(
            static (handler, message, context, token) => handler.HandleAsync(message, context, token));
        HandlerInvokerRegistry.RegisterInvoker<GetOrderHandler, GetOrder, OrderView>(
            static (handler, message, context, token) => handler.HandleAsync(message, context, token));
        HandlerInvokerRegistry.RegisterInvoker<RenameOrderHandler, RenameOrder>(
            static (handler, message, context, token) => handler.HandleAsync(message, context, token));
        HandlerInvokerRegistry.RegisterInvoker<OrderSeenHandler, OrderSeen>(
            static (handler, message, context, token) => handler.HandleAsync(message, context, token));

        await using var app = Build(static endpoints =>
        {
            endpoints.DispatchPostBodyAction<CreateOrderRequest, CreateOrder, OrderCreated>(
                "/orders", static (request, _) => new CreateOrder(request.Sku, request.Quantity));
            endpoints.DispatchPostBodyAction<CreateOrder, OrderCreated>("/orders/direct");
            endpoints.DispatchGetAction<GetOrder, OrderView>(
                "/orders/{id}", static (http, _) => ValueTask.FromResult(new GetOrder((string)http.Request.RouteValues["id"]!)));
            endpoints.DispatchPostAction<GetOrder, OrderView>(
                "/orders/{id}/view", static (http, _) => ValueTask.FromResult(new GetOrder((string)http.Request.RouteValues["id"]!)));
            endpoints.DispatchPutAction<RenameOrder>("/orders/{id}", static async (http, token) =>
            {
                var body = await http.Request.ReadFromJsonAsync(ProbeJsonContext.Default.RenameRequest, token);
                return new RenameOrder((string)http.Request.RouteValues["id"]!, body!.Name);
            });
            endpoints.DispatchPutAction<GetOrder, OrderView>(
                "/orders/{id}/view", static (http, _) => ValueTask.FromResult(new GetOrder((string)http.Request.RouteValues["id"]!)));
            endpoints.DispatchPostAction<RenameOrder>(
                "/orders/{id}/rename", static (http, _) => ValueTask.FromResult(new RenameOrder((string)http.Request.RouteValues["id"]!, http.Request.Query["name"]!)));
            endpoints.DispatchDeleteAction<RenameOrder>(
                "/orders/{id}", static (http, _) => ValueTask.FromResult(new RenameOrder((string)http.Request.RouteValues["id"]!, "deleted")));
            endpoints.DispatchDeleteAction<GetOrder, OrderView>(
                "/orders/{id}/view", static (http, _) => ValueTask.FromResult(new GetOrder((string)http.Request.RouteValues["id"]!)));
            endpoints.DispatchPostEvent<OrderSeen>(
                "/orders/{id}/seen", static (http, _) => ValueTask.FromResult(new OrderSeen((string)http.Request.RouteValues["id"]!)));
        });
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        using var client = new HttpClient { BaseAddress = new Uri(address) };

        var created = await client.PostAsJsonAsync("/orders", new CreateOrderRequest("widget", 3), ProbeJsonContext.Default.CreateOrderRequest);
        var createdBody = await created.Content.ReadFromJsonAsync(ProbeJsonContext.Default.OrderCreated);
        Check(created.StatusCode == HttpStatusCode.OK && createdBody is { Id: "widget-3" }, "body action built by a factory returns its typed response");

        var direct = await client.PostAsJsonAsync("/orders/direct", new CreateOrder("gadget", 2), ProbeJsonContext.Default.CreateOrder);
        var directBody = await direct.Content.ReadFromJsonAsync(ProbeJsonContext.Default.OrderCreated);
        Check(direct.StatusCode == HttpStatusCode.OK && directBody is { Id: "gadget-2" }, "body bound directly as the action returns its typed response");

        var notJson = await client.PostAsync(new Uri("/orders", UriKind.Relative), new StringContent("widget", Encoding.UTF8, "text/plain"));
        Check(notJson.StatusCode == HttpStatusCode.UnsupportedMediaType && CreateOrderHandler.Calls == 2, "a non-JSON body is answered 415 and not dispatched");
        var malformed = await client.PostAsync(new Uri("/orders", UriKind.Relative), new StringContent("{ not json", Encoding.UTF8, "application/json"));
        Check(malformed.StatusCode == HttpStatusCode.BadRequest && CreateOrderHandler.Calls == 2, "a malformed body is answered 400 and not dispatched");
        var empty = await client.PostAsync(new Uri("/orders", UriKind.Relative), new StringContent("null", Encoding.UTF8, "application/json"));
        Check(empty.StatusCode == HttpStatusCode.BadRequest && CreateOrderHandler.Calls == 2, "a null body is answered 400 and not dispatched");

        foreach (var (method, path) in new[] { (HttpMethod.Get, "/orders/a1"), (HttpMethod.Post, "/orders/a2/view"), (HttpMethod.Put, "/orders/a3/view"), (HttpMethod.Delete, "/orders/a4/view") })
        {
            using var response = await client.SendAsync(new HttpRequestMessage(method, path));
            var view = await response.Content.ReadFromJsonAsync(ProbeJsonContext.Default.OrderView);
            Check(response.StatusCode == HttpStatusCode.OK && view?.Id == path.Split('/')[2], $"{method} binder action returns its typed response");
        }

        var renamed = await client.PutAsJsonAsync("/orders/b1", new RenameRequest("first"), ProbeJsonContext.Default.RenameRequest);
        Check(renamed.StatusCode == HttpStatusCode.Accepted && RenameOrderHandler.Last == "b1:first", "PUT binder action reads its own JSON body");
        var queried = await client.PostAsync(new Uri("/orders/b2/rename?name=second", UriKind.Relative), content: null);
        Check(queried.StatusCode == HttpStatusCode.Accepted && RenameOrderHandler.Last == "b2:second", "POST binder action reads route and query values");
        var deleted = await client.DeleteAsync(new Uri("/orders/b3", UriKind.Relative));
        Check(deleted.StatusCode == HttpStatusCode.Accepted && RenameOrderHandler.Last == "b3:deleted", "DELETE binder action is dispatched");
        var seen = await client.PostAsync(new Uri("/orders/c1/seen", UriKind.Relative), content: null);
        Check(seen.StatusCode == HttpStatusCode.Accepted && OrderSeenHandler.Last == "c1", "POST binder event is dispatched");

        await app.StopAsync();

        // A type the application's JSON options do not describe must stop the application while endpoints are
        // mapped, and the message must name it.
        ExpectRefusal(static endpoints => endpoints.DispatchPostBodyAction<Undescribed, CreateOrder, OrderCreated>(
            "/undescribed", static (_, _) => new CreateOrder("x", 1)), nameof(Undescribed), "request body with no JSON metadata is refused by name");
        ExpectRefusal(static endpoints => endpoints.DispatchGetAction<UndescribedQuery, Undescribed>(
            "/undescribed", static (_, _) => ValueTask.FromResult(new UndescribedQuery())), nameof(Undescribed), "response with no JSON metadata is refused by name");

        Console.WriteLine($"PASS Native AOT endpoint registration: checks={_checks}, dynamicCodeSupported={RuntimeFeature.IsDynamicCodeSupported}");
        return 0;
    }

    private static WebApplication Build(Action<IEndpointRouteBuilder> map)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Services.ConfigureHttpJsonOptions(static options =>
            options.SerializerOptions.TypeInfoResolverChain.Insert(0, ProbeJsonContext.Default));
        builder.Services.AddAotEventSerializer(ProbeJsonContext.Default);
        builder.Services.AddActionHandler<CreateOrder, OrderCreated, CreateOrderHandler>(ServiceLifetime.Singleton);
        builder.Services.AddActionHandler<GetOrder, OrderView, GetOrderHandler>(ServiceLifetime.Singleton);
        builder.Services.AddActionHandler<RenameOrder, RenameOrderHandler>(ServiceLifetime.Singleton);
        builder.Services.AddEventHandler<OrderSeen, OrderSeenHandler>(ServiceLifetime.Singleton);
        builder.Services.AddDispatch(static _ => { });
        var app = builder.Build();
        map(app);
        return app;
    }

    private static void ExpectRefusal(Action<IEndpointRouteBuilder> map, string typeName, string name)
    {
        try
        {
            _ = Build(map);
        }
        catch (InvalidOperationException exception) when (exception.Message.Contains(typeName, StringComparison.Ordinal)
            && exception.Message.Contains("ConfigureHttpJsonOptions", StringComparison.Ordinal))
        {
            _checks++;
            return;
        }

        throw new InvalidOperationException("FAILED: " + name);
    }

    private static void Check(bool condition, string name)
    {
        if (!condition) { throw new InvalidOperationException("FAILED: " + name); }
        _checks++;
    }
}

internal sealed record CreateOrderRequest(string Sku, int Quantity);
internal sealed record CreateOrder(string Sku, int Quantity) : IDispatchAction<OrderCreated>;
internal sealed record OrderCreated(string Id);
internal sealed record GetOrder(string Id) : IDispatchAction<OrderView>;
internal sealed record OrderView(string Id);
internal sealed record RenameRequest(string Name);
internal sealed record RenameOrder(string Id, string Name) : IDispatchAction;
internal sealed record OrderSeen(string Id) : IDispatchEvent;
internal sealed record Undescribed(string Value);
internal sealed record UndescribedQuery : IDispatchAction<Undescribed>;

internal sealed class CreateOrderHandler : IActionHandler<CreateOrder, OrderCreated>
{
    public static int Calls;

    public ValueTask<OrderCreated> HandleAsync(CreateOrder action, IMessageContext context, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref Calls);
        return ValueTask.FromResult(new OrderCreated($"{action.Sku}-{action.Quantity}"));
    }
}

internal sealed class GetOrderHandler : IActionHandler<GetOrder, OrderView>
{
    public ValueTask<OrderView> HandleAsync(GetOrder action, IMessageContext context, CancellationToken cancellationToken) =>
        ValueTask.FromResult(new OrderView(action.Id));
}

internal sealed class RenameOrderHandler : IActionHandler<RenameOrder>
{
    public static string? Last;

    public ValueTask HandleAsync(RenameOrder action, IMessageContext context, CancellationToken cancellationToken)
    {
        Last = $"{action.Id}:{action.Name}";
        return ValueTask.CompletedTask;
    }
}

internal sealed class OrderSeenHandler : IEventHandler<OrderSeen>
{
    public static string? Last;

    public ValueTask HandleAsync(OrderSeen message, IMessageContext context, CancellationToken cancellationToken)
    {
        Last = message.Id;
        return ValueTask.CompletedTask;
    }
}

[JsonSourceGenerationOptions(System.Text.Json.JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(CreateOrderRequest))]
[JsonSerializable(typeof(CreateOrder))]
[JsonSerializable(typeof(OrderCreated))]
[JsonSerializable(typeof(OrderView))]
[JsonSerializable(typeof(RenameRequest))]
[JsonSerializable(typeof(string))]
internal sealed partial class ProbeJsonContext : JsonSerializerContext;
