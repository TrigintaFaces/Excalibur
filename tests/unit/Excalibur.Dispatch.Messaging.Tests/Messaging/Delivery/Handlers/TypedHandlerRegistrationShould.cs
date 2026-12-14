// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Delivery.Handlers;
using Excalibur.Dispatch.Messaging;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Tests.Messaging.Delivery.Handlers;

[Trait("Category", "Unit")]
[Trait("Component", "Core")]
[Trait("Pattern", "FACTORY")]
public sealed class TypedHandlerRegistrationShould
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DispatchAllFourShapesBeforeOrAfterComposition(bool registerAfter)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        if (registerAfter) { services.AddDispatch(static _ => { }); }
        services.AddActionHandler<Command, CommandHandler>().ShouldBeSameAs(services);
        services.AddActionHandler<RegistrationQuery, int, QueryHandler>().ShouldBeSameAs(services);
        services.AddEventHandler<Notification, NotificationHandler>().ShouldBeSameAs(services);
        services.AddDocumentHandler<Document, DocumentHandler>().ShouldBeSameAs(services);
        if (!registerAfter) { services.AddDispatch(static _ => { }); }
        await using var provider = services.BuildServiceProvider();
        var dispatcher = provider.GetRequiredService<IDispatcher>();
        for (var index = 0; index < 2; index++)
        {
            var command = new Command();
            var context = new MessageContext(command, provider);
            (await dispatcher.DispatchAsync(command, context, CancellationToken.None)).Succeeded.ShouldBeTrue();
            command.Observed.ShouldBeSameAs(context);
            command.Calls.ShouldBe(1);
            var query = new RegistrationQuery();
            context = new MessageContext(query, provider);
            var result = await dispatcher.DispatchAsync<RegistrationQuery, int>(query, context, CancellationToken.None);
            result.Succeeded.ShouldBeTrue();
            result.ReturnValue.ShouldBe(42);
            query.Observed.ShouldBeSameAs(context);
            query.Calls.ShouldBe(1);
            var notification = new Notification();
            context = new MessageContext(notification, provider);
            (await dispatcher.DispatchAsync(notification, context, CancellationToken.None)).Succeeded.ShouldBeTrue();
            notification.Observed.ShouldBeSameAs(context);
            notification.Calls.ShouldBe(1);
            var document = new Document();
            context = new MessageContext(document, provider);
            (await dispatcher.DispatchAsync(document, context, CancellationToken.None)).Succeeded.ShouldBeTrue();
            document.Observed.ShouldBeSameAs(context);
            document.Calls.ShouldBe(1);
        }
    }

    [Theory]
    [InlineData(ServiceLifetime.Transient)]
    [InlineData(ServiceLifetime.Scoped)]
    [InlineData(ServiceLifetime.Singleton)]
    public void PreserveRequestedConcreteLifetime(ServiceLifetime lifetime)
    {
        var services = new ServiceCollection().AddActionHandler<Command, CommandHandler>(lifetime);
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        using var first = provider.CreateScope();
        using var second = provider.CreateScope();
        var handler = first.ServiceProvider.GetRequiredService<CommandHandler>();
        var repeated = first.ServiceProvider.GetRequiredService<CommandHandler>();
        var anotherScope = second.ServiceProvider.GetRequiredService<CommandHandler>();
        ReferenceEquals(handler, repeated).ShouldBe(lifetime != ServiceLifetime.Transient);
        ReferenceEquals(handler, anotherScope).ShouldBe(lifetime == ServiceLifetime.Singleton);
        // Implementation-type descriptors preserve the existing independent interface/concrete semantics.
        first.ServiceProvider.GetRequiredService<IActionHandler<Command>>().ShouldNotBeSameAs(handler);
    }

    [Fact]
    public async Task HonorAnExistingConcreteRegistrationForDispatch()
    {
        // THE HANDLER READS THE CONTEXT PER CALL RATHER THAN HOLDING IT, and that is the point of this arm
        // rather than an incidental detail. It asserts that an existing concrete registration is the one the
        // dispatcher uses -- a DI identity property. It used to assert that with a SHARED instance of a
        // handler carrying a settable IMessageContext property, and to check the context by reading that
        // property afterwards. That composition is refused now, correctly: one instance serving every
        // dispatch, with the context written into it per message, means concurrent dispatches read each
        // other's tenant and correlation id. The arm was pinning the leak as the requirement.
        //
        // Every property it checked is still checked here -- the registration is honoured, the dispatcher
        // invokes that instance, and the right context reaches the handler -- using the arrangement a
        // consumer is told to use for a shared handler: take IMessageContextAccessor and read Current.
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(provider => new AccessorCommandHandler(provider.GetRequiredService<IMessageContextAccessor>()));
        services.AddActionHandler<Command, AccessorCommandHandler>(ServiceLifetime.Transient);
        services.AddDispatch(static _ => { });
        services.AddMessageContextAccessor();
        await using var built = services.BuildServiceProvider();
        var expected = built.GetRequiredService<AccessorCommandHandler>();
        built.GetRequiredService<AccessorCommandHandler>().ShouldBeSameAs(expected, "the existing concrete registration is shared, so it must resolve to one instance");
        var message = new Command();
        var context = new MessageContext(message, built);
        (await built.GetRequiredService<IDispatcher>().DispatchAsync(message, context, CancellationToken.None)).Succeeded.ShouldBeTrue();
        expected.Observed.ShouldBeSameAs(context, "the dispatcher must invoke the registered instance, and that instance must see this dispatch's context");
        message.Calls.ShouldBe(1);
    }

    [Fact]
    public async Task RetainMixedEventRegistrationsAndDeduplicateRepeatedHandlerTypes()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddEventHandler<Notification, NotificationHandler>();
        services.AddEventHandler<Notification, NotificationHandler>();
        PrecompiledDirectDispatchRegistry.RegisterEventHandler<Notification, SecondNotificationHandler>();
        services.AddTransient<SecondNotificationHandler>();
        services.AddTransient<IEventHandler<Notification>, SecondNotificationHandler>();
        services.AddDispatch(static _ => { });
        await using var provider = services.BuildServiceProvider();
        var message = new Notification();
        var context = new MessageContext(message, provider);
        (await provider.GetRequiredService<IDispatcher>().DispatchAsync(message, context, CancellationToken.None)).Succeeded.ShouldBeTrue();
        message.Calls.ShouldBe(1);
        message.SecondCalls.ShouldBe(1);
        message.Observed.ShouldBeSameAs(context);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PreserveLastRegistrationForActions(bool typedLast)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        if (!typedLast) { services.AddActionHandler<Command, CommandHandler>(); }
        services.AddTransient<IActionHandler<Command>, OtherCommandHandler>();
        services.AddTransient<OtherCommandHandler>();
        if (typedLast) { services.AddActionHandler<Command, CommandHandler>(); }
        services.AddDispatch(static _ => { });
        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<IHandlerRegistry>().TryGetHandler(typeof(Command), out var entry).ShouldBeTrue();
        entry.HandlerType.ShouldBe(typedLast ? typeof(CommandHandler) : typeof(OtherCommandHandler));
    }

    [Fact]
    public void RejectInvalidArgumentsWithoutMutatingServices()
    {
        Should.Throw<ArgumentNullException>(() => TypedHandlerServiceCollectionExtensions.AddActionHandler<Command, CommandHandler>(null!));
        var services = new ServiceCollection();
        Should.Throw<ArgumentOutOfRangeException>(() => services.AddActionHandler<Command, CommandHandler>((ServiceLifetime)99));
        services.Count.ShouldBe(0);
    }

#pragma warning disable CA1034 // Public fixture types are required for normal DI activation.
    public abstract class ObservedMessage { public IMessageContext? Observed { get; set; } public int Calls { get; set; } }
    public sealed class Command : ObservedMessage, IDispatchAction;
    public sealed class RegistrationQuery : ObservedMessage, IDispatchAction<int>;
    public sealed class Notification : ObservedMessage, IDispatchEvent { public int SecondCalls { get; set; } }
    public sealed class Document : ObservedMessage, IDispatchDocument;
    public abstract class ContextHandler { public IMessageContext? Context { get; set; } }
    public sealed class CommandHandler : ContextHandler, IActionHandler<Command>
    {
        public ValueTask HandleAsync(Command message, IMessageContext context, CancellationToken cancellationToken) { message.Observed = Context; message.Calls++; return ValueTask.CompletedTask; }
    }
    /// <summary>
    /// Reads the message context per call instead of having it written into the instance, which is what
    /// makes it safe to share one of these across dispatches.
    /// </summary>
    public sealed class AccessorCommandHandler(IMessageContextAccessor contexts) : IActionHandler<Command>
    {
        // A FIELD plus a get-only property, deliberately. Context injection targets any instance property
        // of type IMessageContext that has a setter -- including a PRIVATE one, since the discovery reads
        // SetMethod rather than its accessibility. So `{ get; private set; }` here would declare this
        // handler as context-RECEIVING, and sharing one instance of it would then be refused, which is the
        // whole arrangement this arm is avoiding. Exposing the captured value without a setter keeps the
        // handler a pure accessor reader.
        private IMessageContext? _observed;

        public IMessageContext? Observed => _observed;

        public ValueTask HandleAsync(Command message, IMessageContext context, CancellationToken cancellationToken)
        {
            _observed = contexts.MessageContext;
            message.Calls++;
            return ValueTask.CompletedTask;
        }
    }

    public sealed class OtherCommandHandler : IActionHandler<Command>
    {
        public ValueTask HandleAsync(Command message, IMessageContext context, CancellationToken cancellationToken) => ValueTask.CompletedTask;
    }
    public sealed class QueryHandler : ContextHandler, IActionHandler<RegistrationQuery, int>
    {
        public ValueTask<int> HandleAsync(RegistrationQuery message, IMessageContext context, CancellationToken cancellationToken) { message.Observed = Context; message.Calls++; return ValueTask.FromResult(42); }
    }
    public sealed class NotificationHandler : ContextHandler, IEventHandler<Notification>
    {
        public ValueTask HandleAsync(Notification message, IMessageContext context, CancellationToken cancellationToken) { message.Observed = Context; message.Calls++; return ValueTask.CompletedTask; }
    }
    public sealed class SecondNotificationHandler : ContextHandler, IEventHandler<Notification>
    {
        public ValueTask HandleAsync(Notification message, IMessageContext context, CancellationToken cancellationToken) { Context.ShouldBeSameAs(message.Observed); message.SecondCalls++; return ValueTask.CompletedTask; }
    }
    public sealed class DocumentHandler : ContextHandler, IDocumentHandler<Document>
    {
        public Task HandleAsync(Document message, IMessageContext context, CancellationToken cancellationToken) { message.Observed = Context; message.Calls++; return Task.CompletedTask; }
    }
#pragma warning restore CA1034
}
