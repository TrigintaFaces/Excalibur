// The gRPC adapter hand-rolled its own inbound MessageContext instead of calling the shared
// TransportContextFactory.CreateForReceive, so a command received over gRPC arrived UNTENANTED while
// the same command over the eight factory-using adapters carried a tenant. Measured before the fix:
// GrpcTransportAdapter.ReceiveAsync constructed `new MessageContext(message, services)` and set only
// MessageDirection -- six of the factory's seven properties were simply absent (MessageId,
// CorrelationId, the IDomainEvent.Metadata tenant term, the ambient tenant fallback, MessageType,
// ReceivedTimestampUtc).
//
// These arms are the gRPC twin of N00ucuTransportActionTenantProof, which binds the same property
// through the REAL, unmocked RabbitMQTransportAdapter. Only the gRPC wire boundary is faked
// (GrpcChannel to an address nothing listens on, a faked ITransportSender, a real
// DispatchJsonSerializer) -- none of the three is touched by ReceiveAsync(object, IDispatcher, ct),
// which takes an already-deserialized IDispatchMessage. Every line of context-construction logic
// under test is real production code, on the DEFAULT container (AddDispatch() only, no tenancy call).
//
// SAFETY AND LIVENESS, both arms, because the propagating arm alone is satisfied by a fix that stamps
// a constant. The second arm asserts that absence stays absence: a host with no ambient tenant
// established must NOT have one fabricated for it. That is the pair the RabbitMQ lock already carries,
// and it is the pair that caught a previous fix which resolved the fallback through ITenantContext and
// would have stamped __default__ unconditionally on the shipped default registration.

using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Delivery.Handlers;
using Excalibur.Dispatch.Features;
using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.Serialization;
using Excalibur.Dispatch.Transport;
using Excalibur.Dispatch.Transport.Grpc;

using Grpc.Net.Client;

namespace Excalibur.Dispatch.Transport.Tests;

[Trait("Category", "Unit")]
[Trait("Component", "Transport.Grpc")]
public sealed class GrpcReceiveContextParityShould
{
	// The bundled source generator cannot name a `private` nested type in generated code, so it emits no
	// invoker for the handler below and `LocalMessageBus` refuses to construct. Registering the pair here
	// is the shipped remedy and it works precisely because a generic type argument need only be
	// accessible AT THE CALL SITE: from inside this class both types are visible, which is the one thing
	// the generator -- writing from another file -- cannot do. A static constructor runs once per class
	// and the CLR makes it thread-safe, which matters because the registry is process-global.
	static GrpcReceiveContextParityShould() =>
		HandlerInvokerRegistry.RegisterInvoker<PlainCommandHandler, PlainCommand>(
			static (handler, action, context, token) => handler.HandleAsync(action, context, token));

	private sealed record PlainCommand : IDispatchAction;

	private sealed class Capture
	{
		public bool HandlerInvoked { get; set; }
		public string? ContextTenantId { get; set; }
		public string? ContextMessageId { get; set; }
	}

	// Reads the context it is handed as a parameter, which is what a handler on the default container
	// does: that container registers no ambient accessor.
	private sealed class PlainCommandHandler(Capture capture)
		: IActionHandler<PlainCommand>
	{
		public ValueTask HandleAsync(PlainCommand action, IMessageContext context, CancellationToken cancellationToken)
		{
			capture.HandlerInvoked = true;
			capture.ContextTenantId = context.GetTenantId();
			capture.ContextMessageId = context.MessageId;
			return ValueTask.CompletedTask;
		}
	}

	private static GrpcTransportAdapter BuildRealAdapter()
	{
		// Port 1 is chosen so a stray connection attempt fails fast rather than reaching a real
		// service. GrpcChannel.ForAddress does not connect on construction, and ReceiveAsync never
		// touches the channel, the sender or the serializer.
		var channel = GrpcChannel.ForAddress("http://localhost:1");
		var sender = A.Fake<ITransportSender>();
		var serializer = new DispatchJsonSerializer();
		var logger = Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance
			.CreateLogger<GrpcTransportAdapter>();

		return new GrpcTransportAdapter(channel, sender, serializer, logger);
	}

	private static ServiceProvider BuildDefaultContainer(Capture capture)
	{
		var services = new ServiceCollection();
		services.AddLogging();
		services.AddSingleton(capture);

		// The CONFIGURE overload, because it performs no implicit assembly scan -- the framework's own
		// comment calls this the explicit, trimming-compatible composition path. A bare AddDispatch()
		// falls back to scanning the entry assembly, which drags all 13 of this assembly's private
		// nested handlers into the registry; the bus then refuses to construct unless every one has a
		// compiled invoker, and only each handler's own enclosing type can supply that, lazily, when
		// that type is first touched. No scan means the registry holds only the pair registered below.
		_ = services.AddDispatch(static _ => { });
		_ = services.AddActionHandler<PlainCommand, PlainCommandHandler>();
		return services.BuildServiceProvider();
	}

	[Fact]
	public async Task ThreadTheAmbientTenantOntoTheContext_WhenACommandIsReceivedOverGrpc()
	{
		var capture = new Capture();
		await using var provider = BuildDefaultContainer(capture);
		var dispatcher = provider.GetRequiredService<IDispatcher>();
		var adapter = BuildRealAdapter();

		const string realTenantId = "tenant-42";

		IMessageResult receiveResult;
		using (TenantContextHolder.BeginScope(realTenantId))
		{
			receiveResult = await adapter.ReceiveAsync(new PlainCommand(), dispatcher, CancellationToken.None);
		}

		// Diagnostics first, so a failure to dispatch at all is not read as a tenancy failure.
		receiveResult.Succeeded.ShouldBeTrue($"receive failed: {receiveResult.ErrorMessage}");
		capture.HandlerInvoked.ShouldBeTrue("PlainCommandHandler was never invoked");

		// THE MEASUREMENT. A plain IDispatchAction carries no IDomainEvent.Metadata, so the only thing
		// that can supply a tenant here is the factory's ambient fallback, which reads
		// TenantContextHolder.Current directly. The hand-rolled context never called it.
		capture.ContextTenantId.ShouldBe(realTenantId);

		// The identity half of the same omission: the factory assigns MessageId, the hand-rolled
		// context left it unset. Asserted here because it is free and it is the term every
		// deduplicating consumer keys on.
		capture.ContextMessageId.ShouldNotBeNullOrWhiteSpace();
	}

	[Fact]
	public async Task LeaveTheContextUntenanted_WhenNoAmbientTenantIsEstablished()
	{
		var capture = new Capture();
		await using var provider = BuildDefaultContainer(capture);
		var dispatcher = provider.GetRequiredService<IDispatcher>();
		var adapter = BuildRealAdapter();

		// No TenantContextHolder scope at all: the shape of a single-tenant host that never calls a
		// tenancy API.
		var receiveResult = await adapter.ReceiveAsync(new PlainCommand(), dispatcher, CancellationToken.None);

		receiveResult.Succeeded.ShouldBeTrue($"receive failed: {receiveResult.ErrorMessage}");
		capture.HandlerInvoked.ShouldBeTrue("PlainCommandHandler was never invoked");

		// Absence stays absence. A fix that stamped a constant -- __default__, the single-tenant
		// sentinel, anything -- would pass the arm above and fail here, which is the whole reason this
		// arm exists.
		capture.ContextTenantId.ShouldBeNull();
	}
}
