// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.ComponentModel.DataAnnotations;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

using Excalibur.Compliance;
using Excalibur.Compliance.Masking;
using Excalibur.Dispatch;
using Excalibur.Dispatch.Configuration;
using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Features;
using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.Observability.Context;
using Excalibur.Dispatch.Routing;
using Excalibur.Dispatch.Serialization;
using Excalibur.Dispatch.Transport;
using Excalibur.EventSourcing;
using Excalibur.EventSourcing.InMemory;
using Excalibur.Security;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Excalibur.Dispatch.Tests.Harnesses.AotDefaults;

/// <summary>
/// Native AOT probe for the defaults a trimmed consumer reaches without opting into anything: a host with no events
/// starts without an event serializer, an event-sourced host without one is refused at start, streaming handlers
/// survive the generated registration, attribute validation still sees a property nothing else reads, and
/// notification handlers are delivered without reflection.
/// </summary>
internal static partial class Program
{
	private static int _checks;

	public static async Task<int> Main(string[] args)
	{
		Check(!RuntimeFeature.IsDynamicCodeSupported, "dynamic code must be disabled; run the published native executable");

		await TheOneBlockCompositionIsWarningCleanAndDispatches();
		await DispatchOnlyHostStartsWithoutAnEventSerializer();
		await EventSourcedHostWithoutAnEventSerializerIsRefusedAtStart();
		StreamingHandlersSurviveTheGeneratedRegistration();
		await AttributeValidationSeesAPropertyNothingElseReads();
		await NotificationHandlersAreDeliveredWithoutReflection();
		await AHandlerWithoutATypedDispatcherIsRefusedAtStart();
		await GrpcAdapterSerializesThroughTheRegisteredMessageSerializer();
		ContextTraceEnrichmentRunsWithoutReflection();
		await SignedMessagesRoundTripWithoutReflection();
		MarkedValuesAreMaskedWithoutReflection();
		await A3PermissionIsCheckedAgainstTheResourceTheMessageNames();

		Console.WriteLine($"PASS {_checks} checks");
		return 0;
	}

	private static async Task SignedMessagesRoundTripWithoutReflection()
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		// The AOT application gives the message serializer its own generated metadata; signing uses it.
		_ = services.AddSingleton(_ => new DispatchJsonSerializer(jsonContext: ProbeJson.Default));
		_ = services.AddSingleton<IKeyProvider, FixedKeyProvider>();
		_ = services.AddMessageSigning(o => o.DefaultKeyId = "probe");
		using var provider = services.BuildServiceProvider();
		var signing = provider.GetRequiredService<MessageSigningMiddleware>();

		var outbound = new MessageContext();
		outbound.GetOrCreateRoutingFeature().RoutingDecision = RoutingDecision.Success("probe", ["probe"]);
		var sent = await signing.InvokeAsync(new Shipped { Parcel = "p-1" }, outbound,
			static (_, _, _) => new ValueTask<IMessageResult>(MessageResult.Success()), CancellationToken.None);
		Check(sent.Succeeded, $"a message is signed under Native AOT: {sent.ErrorMessage}");

		var inbound = new MessageContext();
		inbound.SetMessageDirection(MessageDirection.Inbound);
		foreach (var (key, value) in outbound.GetPropagatedItems())
		{
			inbound.SetPropagatedItem(key, value);
		}

		var handled = false;
		var received = await signing.InvokeAsync(new Shipped { Parcel = "p-1" }, inbound, (_, _, _) =>
		{
			handled = true;
			return new ValueTask<IMessageResult>(MessageResult.Success());
		}, CancellationToken.None);
		Check(received.Succeeded && handled, $"the signature verifies under Native AOT: {received.ErrorMessage}");
	}

	private static void MarkedValuesAreMaskedWithoutReflection()
	{
		var masked = new RegexDataMasker().MaskObject(
			new ProbeCustomer { FullName = "Jane Doe", Address = new ProbeAddress { Street = "12 Elm Row" }, Note = "mornings" },
			ProbeJson.Default.ProbeCustomer);

		Check(masked.FullName?.Contains("Jane", StringComparison.Ordinal) == false, "a marked value is masked under Native AOT");
		Check(masked.Address?.Street?.Contains("Elm", StringComparison.Ordinal) == false, "a marked nested value is masked under Native AOT");
		Check(masked.Note == "mornings", "an unmarked value is kept under Native AOT");
	}

	/// <summary>
	///     The composition we tell a consumer to write: one block through the Excalibur builder, handlers
	///     registered by the source generator, nothing reflective. This project publishes with
	///     ILLinkTreatWarningsAsErrors and TreatWarningsAsErrors, so the ARM IS THE BUILD -- a trim or AOT
	///     diagnostic on this call fails the publish rather than printing a warning nobody reads.
	/// </summary>
	/// <remarks>
	///     The bridge used to carry RequiresUnreferencedCode and RequiresDynamicCode unconditionally,
	///     because its null-coalescing default was the entry-assembly scan. So the one composition that
	///     reflects over nothing still received both diagnostics, and the AOT-safe path could not be made
	///     warning-clean at all. A false positive on an AOT analyzer trains consumers to suppress it, and
	///     a suppressed analyzer cannot report the real violations afterwards.
	/// </remarks>
	private static async Task TheOneBlockCompositionIsWarningCleanAndDispatches()
	{
		var builder = Host.CreateApplicationBuilder();
		_ = builder.Services.AddExcalibur(x => x.AddDispatch(dispatch => dispatch.AddDiscoveredHandlers()));
		using var host = builder.Build();

		await host.StartAsync();
		var result = await host.Services.GetRequiredService<IDispatcher>().DispatchAsync(new Ping(), CancellationToken.None);
		Check(result.Succeeded, $"one-block composition through the Excalibur builder dispatches: {result.ErrorMessage}");
		await host.StopAsync();
	}

	private static async Task DispatchOnlyHostStartsWithoutAnEventSerializer()
	{
		var builder = Host.CreateApplicationBuilder();
		_ = builder.Services.AddDispatch(dispatch => dispatch.AddDiscoveredHandlers());
		using var host = builder.Build();

		await host.StartAsync();
		var result = await host.Services.GetRequiredService<IDispatcher>().DispatchAsync(new Ping(), CancellationToken.None);
		Check(result.Succeeded, $"dispatch-only host dispatches: {result.ErrorMessage}");

		var refused = Catch(() => host.Services.GetRequiredService<IEventSerializer>());
		Check(refused?.Message.Contains("AddAotEventSerializer", StringComparison.Ordinal) == true,
			"resolving the event serializer still names the fix");
		await host.StopAsync();
	}

	private static async Task EventSourcedHostWithoutAnEventSerializerIsRefusedAtStart()
	{
		var builder = Host.CreateApplicationBuilder();
		_ = builder.Services.AddExcalibur(x => x.AddEventSourcing(es =>
		{
			es.UseInMemory();
			_ = es.RegisterEventTypes<Placed>();
		}));
		using var host = builder.Build();

		var refused = await CatchAsync(() => host.StartAsync());
		Check(refused?.Message.Contains("No event serializer is registered", StringComparison.Ordinal) == true,
			$"event-sourced host without a serializer is refused at start: {refused?.Message}");
	}

	private static void StreamingHandlersSurviveTheGeneratedRegistration()
	{
		var services = new ServiceCollection();
		_ = services.AddDispatch(dispatch => dispatch.AddDiscoveredHandlers());
		using var provider = services.BuildServiceProvider();

		Check(provider.GetService<IStreamConsumerHandler<ProbeBatch>>() is BatchConsumer, "stream consumer handler is registered");
		Check(provider.GetService<IStreamingDocumentHandler<ProbeBatch, string>>() is BatchExpander, "streaming document handler is registered");
		Check(provider.GetService<IStreamTransformHandler<ProbeBatch, string>>() is BatchTransformer, "stream transform handler is registered");
		Check(provider.GetService<IProgressDocumentHandler<ProbeBatch>>() is BatchProgress, "progress document handler is registered");
	}

	private static async Task AttributeValidationSeesAPropertyNothingElseReads()
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddDispatch(dispatch => dispatch.AddDiscoveredHandlers().UseValidation().WithDataAnnotationsValidation());
		await using var provider = services.BuildServiceProvider();
		var dispatcher = provider.GetRequiredService<IDispatcher>();

		// Audited is read by nothing but the validator, so only the generated rooting keeps it in the image.
		var refused = await CatchAsync(() => dispatcher.DispatchAsync(new AuditedRecord { Audited = null }, CancellationToken.None).AsTask());
		Check(refused?.Message.Contains("The Audited field is required.", StringComparison.Ordinal) == true,
			$"a message missing a [Required] property no code reads is refused: {refused?.Message}");

		var admitted = await dispatcher.DispatchAsync(new AuditedRecord { Audited = "yes" }, CancellationToken.None);
		Check(admitted.Succeeded, $"a valid message is admitted: {admitted.ErrorMessage}");
	}

	private static async Task NotificationHandlersAreDeliveredWithoutReflection()
	{
		var builder = Host.CreateApplicationBuilder();
		_ = builder.Services.AddSingleton<Deliveries>();
		_ = builder.Services.AddAotEventSerializer(ProbeJson.Default);
		_ = builder.Services.AddExcalibur(x => x.AddEventSourcing(es =>
		{
			es.UseInMemory();
			_ = es.RegisterEventTypes<Placed>();
			_ = es.AddEventNotificationHandler<Placed, PlacedNotification>();
		}));
		using var host = builder.Build();
		await host.StartAsync();

		_ = await host.Services.GetRequiredService<IEventNotificationBroker>()
			.NotifyAsync([new Placed(7)], new EventNotificationContext("p-1", "Probe", 1, DateTimeOffset.UtcNow));

		Check(host.Services.GetRequiredService<Deliveries>().Total == 7, "notification handler ran natively");
		await host.StopAsync();
	}

	private static async Task AHandlerWithoutATypedDispatcherIsRefusedAtStart()
	{
		var builder = Host.CreateApplicationBuilder();
		_ = builder.Services.AddSingleton<Deliveries>();
		_ = builder.Services.AddAotEventSerializer(ProbeJson.Default);
		_ = builder.Services.AddExcalibur(x => x.AddEventSourcing(es =>
		{
			es.UseInMemory();
			_ = es.RegisterEventTypes<Placed>();
			_ = es.UseEventNotification();
		}));
		_ = builder.Services.AddTransient<IEventNotificationHandler<Placed>, PlacedNotification>();
		using var host = builder.Build();

		var refused = await CatchAsync(() => host.StartAsync());
		Check(refused?.Message.Contains("AddEventNotificationHandler", StringComparison.Ordinal) == true,
			$"a directly registered notification handler is refused at start: {refused?.Message}");
	}

	private static async Task GrpcAdapterSerializesThroughTheRegisteredMessageSerializer()
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		// The AOT application gives the message serializer its own generated metadata.
		_ = services.AddSingleton(_ => new DispatchJsonSerializer(jsonContext: ProbeJson.Default));
		_ = services.AddDispatch(dispatch => dispatch.AddDiscoveredHandlers());
		_ = services.AddGrpcTransport(options => options.ServerAddress = "https://localhost:5001");
		var capture = new CapturingSender();
		_ = services.AddKeyedSingleton<ITransportSender>("default", capture);
		await using var provider = services.BuildServiceProvider();

		var adapter = provider.GetRequiredKeyedService<ITransportAdapter>("default");
		await adapter.SendAsync(new Shipped { Parcel = "p-9" }, "orders", new MessageContext(), CancellationToken.None);

		var body = capture.Sent is { } sent ? System.Text.Encoding.UTF8.GetString(sent.Body.Span) : "<nothing sent>";
		Check(body.Contains("\"parcel\":\"p-9\"", StringComparison.Ordinal), $"gRPC adapter wrote the body natively: {body}");
	}

	private static Exception? Catch(Action action)
	{
		try { action(); return null; }
		catch (Exception error) { return error; }
	}

	private static void ContextTraceEnrichmentRunsWithoutReflection()
	{
		using var listener = new System.Diagnostics.ActivityListener
		{
			ShouldListenTo = static _ => true,
			Sample = static (ref System.Diagnostics.ActivityCreationOptions<System.Diagnostics.ActivityContext> _) =>
				System.Diagnostics.ActivitySamplingResult.AllDataAndRecorded,
		};
		System.Diagnostics.ActivitySource.AddActivityListener(listener);
		using var source = new System.Diagnostics.ActivitySource("AotDefaultsProbe.Context");
		using var activity = source.StartActivity("probe");
		var options = new ContextObservabilityOptions();
		options.Tracing.IncludeCustomItemsInTraces = true;
		options.Tracing.SensitiveFieldPatterns = ["(?i)secret"];
		using var enricher = new ContextTraceEnricher(
			Microsoft.Extensions.Logging.Abstractions.NullLogger<ContextTraceEnricher>.Instance,
			Microsoft.Extensions.Options.Options.Create(options),
			Excalibur.Dispatch.Telemetry.NullTelemetrySanitizer.Instance);
		var context = new MessageContext();
		context.Items["parcel"] = new ProbeParcel("p-9");
		context.Items["apiSecret"] = "hidden";
		enricher.EnrichActivity(activity, context);
		Check(activity?.GetTagItem("context.item.parcel") as string == "ProbeParcel { Id = p-9 }",
			$"a custom context item is rendered natively: {activity?.GetTagItem("context.item.parcel")}");
		Check(activity?.GetTagItem("context.item.apiSecret") is null, "a sensitive context item is skipped natively");
	}

	private sealed record ProbeParcel(string Id);

	private static async Task<Exception?> CatchAsync(Func<Task> action)
	{
		try { await action(); return null; }
		catch (Exception error) { return error; }
	}

	private static void Check(bool condition, string what)
	{
		if (!condition)
		{
			throw new InvalidOperationException("FAIL " + what);
		}

		_checks++;
		Console.WriteLine("ok   " + what);
	}
}

public sealed class Ping : IDispatchAction;

public sealed class PingHandler : IActionHandler<Ping>
{
	public ValueTask HandleAsync(Ping action, IMessageContext context, CancellationToken cancellationToken) => ValueTask.CompletedTask;
}

public sealed class AuditedRecord : IDispatchAction
{
	[Required]
	public string? Audited { get; init; }
}

public sealed class RecordHandler : IActionHandler<AuditedRecord>
{
	public ValueTask HandleAsync(AuditedRecord action, IMessageContext context, CancellationToken cancellationToken) => ValueTask.CompletedTask;
}

public sealed class ProbeBatch : IDispatchDocument;

public sealed class BatchConsumer : IStreamConsumerHandler<ProbeBatch>
{
	public Task HandleAsync(IAsyncEnumerable<ProbeBatch> documents, IMessageContext context, CancellationToken cancellationToken) => Task.CompletedTask;
}

public sealed class BatchExpander : IStreamingDocumentHandler<ProbeBatch, string>
{
	public IAsyncEnumerable<string> HandleAsync(ProbeBatch document, IMessageContext context, CancellationToken cancellationToken) => AsyncEnumerable.Empty<string>();
}

public sealed class BatchTransformer : IStreamTransformHandler<ProbeBatch, string>
{
	public IAsyncEnumerable<string> HandleAsync(IAsyncEnumerable<ProbeBatch> input, IMessageContext context, CancellationToken cancellationToken) => AsyncEnumerable.Empty<string>();
}

public sealed class BatchProgress : IProgressDocumentHandler<ProbeBatch>
{
	public Task HandleAsync(ProbeBatch document, IProgress<DocumentProgress> progress, IMessageContext context, CancellationToken cancellationToken) => Task.CompletedTask;
}

[MessageName("AotDefaultsProbe.Shipped")]
public sealed class Shipped : IDispatchEvent
{
	public string? Parcel { get; init; }
}

internal sealed class CapturingSender : ITransportSender
{
	public TransportMessage? Sent { get; private set; }

	public string Destination => "orders";

	public Task<SendResult> SendAsync(TransportMessage message, CancellationToken cancellationToken)
	{
		Sent = message;
		return Task.FromResult(SendResult.Success("probe"));
	}

	public Task<BatchSendResult> SendBatchAsync(IReadOnlyList<TransportMessage> messages, CancellationToken cancellationToken) =>
		throw new NotSupportedException();

	public Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

	public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

[MessageName("AotDefaultsProbe.Placed")]
public sealed record Placed(int Amount) : DomainEvent;

public sealed class Deliveries
{
	public int Total { get; set; }
}

public sealed class PlacedNotification(Deliveries deliveries) : IEventNotificationHandler<Placed>
{
	public Task HandleAsync(Placed @event, EventNotificationContext context, CancellationToken cancellationToken)
	{
		deliveries.Total += @event.Amount;
		return Task.CompletedTask;
	}
}

internal sealed class FixedKeyProvider : IKeyProvider
{
	public Task<byte[]> GetKeyAsync(string keyId, CancellationToken cancellationToken) => Task.FromResult(new byte[32]);

	public Task StoreKeyAsync(string keyId, byte[] key, CancellationToken cancellationToken) => Task.CompletedTask;

	public Task<byte[]> RotateKeyAsync(string keyId, CancellationToken cancellationToken) => Task.FromResult(new byte[32]);
}

public sealed class ProbeCustomer
{
	[PersonalData(MaskInLogs = true)]
	public string? FullName { get; set; }

	public ProbeAddress? Address { get; set; }

	public string? Note { get; set; }
}

public sealed class ProbeAddress
{
	[PersonalData(MaskInLogs = true)]
	public string? Street { get; set; }
}

[JsonSerializable(typeof(Placed))]
[JsonSerializable(typeof(Shipped))]
[JsonSerializable(typeof(ProbeCustomer))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
	UseStringEnumConverter = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
internal sealed partial class ProbeJson : JsonSerializerContext;
