// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Serialization;

using Excalibur.Dispatch.Configuration;
using Excalibur.Dispatch.Delivery.Handlers;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Hosting.AspNetCore.Tests;

/// <summary>
/// The registration path that binds nothing by reflection: the JSON body helper as it runs on a host without
/// reflection-based serialization, and the overloads where the caller builds the message from the request.
/// </summary>
/// <remarks>
/// A test host has reflection available, so the public body helper would take its reflective branch here. The
/// body arms therefore call the metadata path directly, with the application's JSON options restricted to a
/// source-generated context, which is the configuration a trimmed or Native AOT application runs with.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Platform")]
[SuppressMessage("Design", "CA1034", Justification = "Public DTOs and handlers are discovered by ASP.NET and Dispatch.")]
public sealed partial class MetadataEndpointRegistrationShould : UnitTestBase
{
	/// <summary>
	/// Registers the compiled invoker for this fixture's handler/message pair.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <see cref="Excalibur.Dispatch.Messaging.LocalMessageBus"/> validates its invocation metadata in its
	/// CONSTRUCTOR and throws when a registered handler has no compiled invoker — a deliberate fail-fast
	/// for the ahead-of-time path, because a reflective fallback is the deficiency this framework exists
	/// to remove. Production satisfies it through the source generator; this test project does not
	/// reference the generator, so the pair is registered by hand.
	/// </para>
	/// <para>
	/// <b>This single missing registration failed 25 tests across SEVEN other fixtures</b>, because the
	/// registry is static and the throw happens when the bus is CONSTRUCTED — so any fixture that built a
	/// bus died on a pair declared over here, and the error named a type the failing test had never heard
	/// of. That is why it read as unrelated flakiness rather than one missing line.
	/// </para>
	/// </remarks>
	/// <remarks>
	/// <para>
	/// A MODULE INITIALIZER, not a static constructor, and the difference is the whole fix. A static
	/// constructor runs when ITS OWN class is first touched, so registering here fixed only this
	/// fixture's arms and left the others failing on pairs declared elsewhere. A module initializer runs
	/// once at assembly load, before any test, which is the only timing that works when the registry is
	/// static and the throw happens in the bus CONSTRUCTOR.
	/// </para>
	/// <para>
	/// It lives inside the class rather than in one shared file because several fixtures declare their
	/// handlers <c>private</c>, which no external initializer can name.
	/// </para>
	/// </remarks>
	[System.Runtime.CompilerServices.ModuleInitializer]
	internal static void RegisterInvokers()
	{
		HandlerInvokerRegistry.RegisterInvoker<PlaceOrderHandler, PlaceOrder, Receipt>(
			static (handler, message, context, token) => handler.HandleAsync(message, context, token));
		HandlerInvokerRegistry.RegisterInvoker<UndescribedHandler, UndescribedQuery, Undescribed>(
			static (handler, message, context, token) => handler.HandleAsync(message, context, token));

		// The void-returning overload: an action with no response, and an event.
		HandlerInvokerRegistry.RegisterInvoker<TouchHandler, Touch>(
			static (handler, message, context, token) => handler.HandleAsync(message, context, token));
		HandlerInvokerRegistry.RegisterInvoker<SeenHandler, Seen>(
			static (handler, message, context, token) => handler.HandleAsync(message, context, token));
	}

	[Fact]
	public async Task BindAJsonBodyThroughRegisteredMetadataAndDispatchOnce()
	{
		await using var app = await CreateHostAsync(MapBody).ConfigureAwait(false);
		using var client = app.GetTestClient();

		using var response = await client.PostAsJsonAsync(new Uri("/body", UriKind.Relative), new Order("widget", 7)).ConfigureAwait(false);

		response.StatusCode.ShouldBe(HttpStatusCode.OK);
		(await response.Content.ReadAsStringAsync().ConfigureAwait(false)).ShouldBe("""{"reference":"widget-7"}""");
		app.Services.GetRequiredService<Effects>().Calls.ShouldBe(1);
	}

	[Theory]
	[InlineData(null, null, HttpStatusCode.BadRequest)]
	[InlineData("{broken", "application/json", HttpStatusCode.BadRequest)]
	[InlineData("null", "application/json", HttpStatusCode.BadRequest)]
	[InlineData("widget", "text/plain", HttpStatusCode.UnsupportedMediaType)]
	public async Task RefuseABodyItCannotReadBeforeAnyEffect(string? body, string? mediaType, HttpStatusCode expected)
	{
		await using var app = await CreateHostAsync(MapBody).ConfigureAwait(false);
		using var client = app.GetTestClient();
		using var content = body is null ? null : new StringContent(body, Encoding.UTF8, mediaType!);

		using var response = await client.PostAsync(new Uri("/body", UriKind.Relative), content).ConfigureAwait(false);

		response.StatusCode.ShouldBe(expected);
		app.Services.GetRequiredService<Effects>().Calls.ShouldBe(0);
	}

	[Fact]
	public async Task RefuseARequestTypeWithNoJsonMetadataWhileEndpointsAreMapped()
	{
		var exception = await Should.ThrowAsync<InvalidOperationException>(() => CreateHostAsync(static endpoints =>
			MetadataEndpointDelegates.MapJsonBody<Undescribed, PlaceOrder, Receipt>(
				endpoints, "/undescribed", static (_, _) => new PlaceOrder("x", 1), responseHandler: null))).ConfigureAwait(false);

		exception.Message.ShouldContain(typeof(Undescribed).ToString());
		exception.Message.ShouldContain("/undescribed");
		exception.Message.ShouldContain("ConfigureHttpJsonOptions");
	}

	[Fact]
	public async Task RefuseAResponseTypeWithNoJsonMetadataWhileEndpointsAreMapped()
	{
		var exception = await Should.ThrowAsync<InvalidOperationException>(() => CreateHostAsync(static endpoints =>
			endpoints.DispatchGetAction<UndescribedQuery, Undescribed>(
				"/undescribed", static (_, _) => ValueTask.FromResult(new UndescribedQuery())))).ConfigureAwait(false);

		exception.Message.ShouldContain(typeof(Undescribed).ToString());
	}

	[Fact]
	public async Task MapAResponseTypeWithNoJsonMetadataWhenTheCallerWritesTheResponse()
	{
		// The metadata is only needed for the default conversion. A caller that writes the response itself
		// must not be refused for a type the framework never serializes.
		await using var app = await CreateHostAsync(static endpoints =>
			endpoints.DispatchGetAction<UndescribedQuery, Undescribed>(
				"/undescribed",
				static (_, _) => ValueTask.FromResult(new UndescribedQuery()),
				static (_, result) => Results.Text(result.ReturnValue!.Value))).ConfigureAwait(false);
		using var client = app.GetTestClient();

		(await client.GetStringAsync(new Uri("/undescribed", UriKind.Relative)).ConfigureAwait(false)).ShouldBe("undescribed");
	}

	[Theory]
	[InlineData("GET", "/typed/a1")]
	[InlineData("POST", "/typed/a2")]
	[InlineData("PUT", "/typed/a3")]
	[InlineData("DELETE", "/typed/a4")]
	public async Task DispatchTheActionTheBinderBuildsAndReturnItsTypedResponse(string method, string path)
	{
		await using var app = await CreateHostAsync(MapBinders).ConfigureAwait(false);
		using var client = app.GetTestClient();
		using var request = new HttpRequestMessage(new HttpMethod(method), new Uri(path + "?quantity=3", UriKind.Relative));

		using var response = await client.SendAsync(request).ConfigureAwait(false);

		response.StatusCode.ShouldBe(HttpStatusCode.OK);
		(await response.Content.ReadAsStringAsync().ConfigureAwait(false)).ShouldBe($$"""{"reference":"{{path[7..]}}-3"}""");
	}

	[Theory]
	[InlineData("POST", "/plain/b1")]
	[InlineData("PUT", "/plain/b2")]
	[InlineData("DELETE", "/plain/b3")]
	[InlineData("POST", "/seen/b4")]
	public async Task DispatchTheMessageTheBinderBuildsAndAcceptIt(string method, string path)
	{
		await using var app = await CreateHostAsync(MapBinders).ConfigureAwait(false);
		using var client = app.GetTestClient();
		using var request = new HttpRequestMessage(new HttpMethod(method), new Uri(path, UriKind.Relative));

		using var response = await client.SendAsync(request).ConfigureAwait(false);

		response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
		app.Services.GetRequiredService<Effects>().Last.ShouldBe(path[^2..]);
	}

	[Fact]
	public async Task LetTheBinderReadItsOwnJsonBody()
	{
		await using var app = await CreateHostAsync(static endpoints =>
			endpoints.DispatchPutAction<PlaceOrder, Receipt>("/orders", static async (http, token) =>
			{
				var order = await http.Request.ReadFromJsonAsync(MetadataJsonContext.Default.Order, token).ConfigureAwait(false);
				return new PlaceOrder(order!.Product, order.Quantity);
			})).ConfigureAwait(false);
		using var client = app.GetTestClient();

		using var response = await client.PutAsJsonAsync(new Uri("/orders", UriKind.Relative), new Order("gadget", 2)).ConfigureAwait(false);

		(await response.Content.ReadAsStringAsync().ConfigureAwait(false)).ShouldBe("""{"reference":"gadget-2"}""");
	}

	[Fact]
	public void DeclareAReflectionRequirementOnExactlyTheHelpersThatBindByReflection()
	{
		var helpers = typeof(EndpointRouteBuilderExtensions)
			.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
		helpers.Length.ShouldBe(25, "17 original helpers and 8 binder overloads");

		foreach (var helper in helpers)
		{
			var bindsWithoutReflection = helper.Name == nameof(EndpointRouteBuilderExtensions.DispatchPostBodyAction)
				|| helper.GetParameters().Any(static parameter => parameter.Name is "actionBinder" or "eventBinder");
			var declaresTrim = helper.IsDefined(typeof(RequiresUnreferencedCodeAttribute), inherit: false);
			var declaresDynamic = helper.IsDefined(typeof(RequiresDynamicCodeAttribute), inherit: false);

			declaresTrim.ShouldBe(!bindsWithoutReflection, helper.ToString());
			declaresDynamic.ShouldBe(!bindsWithoutReflection, helper.ToString());
		}

		helpers.Count(static helper => !helper.IsDefined(typeof(RequiresDynamicCodeAttribute), inherit: false)).ShouldBe(10);
	}

	private static void MapBody(IEndpointRouteBuilder endpoints) =>
		MetadataEndpointDelegates.MapJsonBody<Order, PlaceOrder, Receipt>(
			endpoints, "/body", static (order, _) => new PlaceOrder(order.Product, order.Quantity), responseHandler: null);

	private static void MapBinders(IEndpointRouteBuilder endpoints)
	{
		static ValueTask<PlaceOrder> Typed(HttpContext http, CancellationToken token) => ValueTask.FromResult(
			new PlaceOrder((string)http.Request.RouteValues["id"]!, int.Parse(http.Request.Query["quantity"]!, System.Globalization.CultureInfo.InvariantCulture)));
		static ValueTask<Touch> Plain(HttpContext http, CancellationToken token) =>
			ValueTask.FromResult(new Touch((string)http.Request.RouteValues["id"]!));

		_ = endpoints.DispatchGetAction<PlaceOrder, Receipt>("/typed/{id}", Typed);
		_ = endpoints.DispatchPostAction<PlaceOrder, Receipt>("/typed/{id}", Typed);
		_ = endpoints.DispatchPutAction<PlaceOrder, Receipt>("/typed/{id}", Typed);
		_ = endpoints.DispatchDeleteAction<PlaceOrder, Receipt>("/typed/{id}", Typed);
		_ = endpoints.DispatchPostAction<Touch>("/plain/{id}", Plain);
		_ = endpoints.DispatchPutAction<Touch>("/plain/{id}", Plain);
		_ = endpoints.DispatchDeleteAction<Touch>("/plain/{id}", Plain);
		_ = endpoints.DispatchPostEvent<Seen>(
			"/seen/{id}", static (http, _) => ValueTask.FromResult(new Seen((string)http.Request.RouteValues["id"]!)));
	}

	private static async Task<WebApplication> CreateHostAsync(Action<IEndpointRouteBuilder> map)
	{
		var builder = WebApplication.CreateBuilder();
		builder.WebHost.UseTestServer();
		builder.Services.AddSingleton<Effects>();

		// Only the source-generated context: the reflection resolver a test host would otherwise supply is
		// removed, so a type the context does not describe has no metadata, as on a Native AOT host.
		builder.Services.ConfigureHttpJsonOptions(static options =>
		{
			options.SerializerOptions.TypeInfoResolverChain.Clear();
			options.SerializerOptions.TypeInfoResolverChain.Add(MetadataJsonContext.Default);
		});
		builder.Services.AddDispatch(static dispatch =>
			dispatch.AddHandlersFromAssembly(typeof(MetadataEndpointRegistrationShould).Assembly));
		var app = builder.Build();
		try
		{
			map(app);
			await app.StartAsync().ConfigureAwait(false);
			return app;
		}
		catch
		{
			await app.DisposeAsync().ConfigureAwait(false);
			throw;
		}
	}

	public sealed record Order(string Product, int Quantity);
	public sealed record PlaceOrder(string Product, int Quantity) : IDispatchAction<Receipt>;
	public sealed record Receipt(string Reference);
	public sealed record Touch(string Id) : IDispatchAction;
	public sealed record Seen(string Id) : IDispatchEvent;
	public sealed record Undescribed(string Value);
	public sealed record UndescribedQuery : IDispatchAction<Undescribed>;

	public sealed class Effects
	{
		public int Calls { get; set; }
		public string? Last { get; set; }
	}

	public sealed class PlaceOrderHandler(Effects effects) : IActionHandler<PlaceOrder, Receipt>
	{
		public ValueTask<Receipt> HandleAsync(PlaceOrder action, IMessageContext context, CancellationToken cancellationToken)
		{
			effects.Calls++;
			return ValueTask.FromResult(new Receipt($"{action.Product}-{action.Quantity}"));
		}
	}

	public sealed class TouchHandler(Effects effects) : IActionHandler<Touch>
	{
		public ValueTask HandleAsync(Touch action, IMessageContext context, CancellationToken cancellationToken)
		{
			effects.Last = action.Id;
			return ValueTask.CompletedTask;
		}
	}

	public sealed class SeenHandler(Effects effects) : IEventHandler<Seen>
	{
		public ValueTask HandleAsync(Seen message, IMessageContext context, CancellationToken cancellationToken)
		{
			effects.Last = message.Id;
			return ValueTask.CompletedTask;
		}
	}

	public sealed class UndescribedHandler : IActionHandler<UndescribedQuery, Undescribed>
	{
		public ValueTask<Undescribed> HandleAsync(UndescribedQuery action, IMessageContext context, CancellationToken cancellationToken) =>
			ValueTask.FromResult(new Undescribed("undescribed"));
	}

	[JsonSourceGenerationOptions(System.Text.Json.JsonSerializerDefaults.Web)]
	[JsonSerializable(typeof(Order))]
	[JsonSerializable(typeof(Receipt))]
	internal sealed partial class MetadataJsonContext : JsonSerializerContext;
}
