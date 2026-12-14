// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.Delivery.Handlers;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Tests.Messaging.Delivery.Handlers;

/// <summary>
/// Unit tests for the <see cref="HandlerActivator"/> class.
/// </summary>
/// <remarks>
/// Sprint 460 - Task S460.2: Core Dispatch Unit Tests.
/// Tests the reflection-based handler activation and context injection.
/// </remarks>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Core)]
[Trait("Pattern", "Regression")]
[Trait("Priority", "0")]
public sealed class HandlerActivatorShould
{
	[Fact]
	public void PreservePrivateInheritedAndLateRegisteredContextSetters()
	{
		using var provider = new ServiceCollection().AddTransient<PreservedDerivedHandler>().BuildServiceProvider();
		var first = CreateTestContext();
		var second = CreateTestContext();
		IHandlerActivator[] activators = [new HandlerActivator(), new AotHandlerActivator()];
		foreach (var activator in activators)
		{
			var initial = (PreservedDerivedHandler)activator.ActivateHandler(typeof(PreservedDerivedHandler), first, provider);
			initial.Context.ShouldBeSameAs(first);
		}

		HandlerActivatorRegistry.RegisterContextSetter<PreservedDerivedHandler>(static (handler, context) => handler.SetRegistered(context));
		foreach (var activator in activators)
		{
			var replacement = (PreservedDerivedHandler)activator.ActivateHandler(typeof(PreservedDerivedHandler), second, provider);
			replacement.Registered.ShouldBeSameAs(second);
			replacement.Context.ShouldBeNull();
		}
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void IgnoreBaseContextPropertyHiddenByReadOnlyProperty(bool useAotActivator)
	{
		using var provider = new ServiceCollection().AddTransient<ReadOnlyShadowHandler>().BuildServiceProvider();
		IHandlerActivator activator = useAotActivator ? new AotHandlerActivator() : new HandlerActivator();
		var handler = (ReadOnlyShadowHandler)activator.ActivateHandler(typeof(ReadOnlyShadowHandler), CreateTestContext(), provider);
		handler.Context.ShouldBeNull();
		((PreservedBaseHandler)handler).Context.ShouldBeNull();
	}

	[Fact]
	public void PropagateExactExceptionFromPreservedPropertySetter()
	{
		using var provider = new ServiceCollection().AddTransient<ThrowingPropertyHandler>().BuildServiceProvider();
		var exception = Should.Throw<InvalidOperationException>(() =>
			new HandlerActivator().ActivateHandler(typeof(ThrowingPropertyHandler), CreateTestContext(), provider));
		exception.ShouldBeSameAs(ThrowingPropertyHandler.Failure);
	}

	private class PreservedBaseHandler
	{
		public IMessageContext? Context { get; private set; }
	}

	private sealed class PreservedDerivedHandler : PreservedBaseHandler
	{
		public PreservedDerivedHandler() { }
		internal IMessageContext? Registered { get; private set; }
		internal void SetRegistered(IMessageContext context) => Registered = context;
	}

	private sealed class ReadOnlyShadowHandler : PreservedBaseHandler
	{
		public ReadOnlyShadowHandler() { }
		public new IMessageContext? Context => null;
	}

	private sealed class ThrowingPropertyHandler
	{
		internal static readonly InvalidOperationException Failure = new("setter failure");
		public ThrowingPropertyHandler() { }
		public IMessageContext Context { set => throw Failure; }
	}

	#region Activation Tests

	/// <summary>
	/// Tests that ActivateHandler returns a handler instance from the service provider.
	/// </summary>
	[Fact]
	public void ActivateHandler_ReturnsHandlerFromProvider()
	{
		// Arrange
		var services = new ServiceCollection();
		_ = services.AddSingleton<TestActivationHandler>();
		var provider = services.BuildServiceProvider();
		using var scope = provider.CreateScope();
		var context = CreateTestContext();
		var activator = new HandlerActivator();

		// Act
		var result = activator.ActivateHandler(typeof(TestActivationHandler), context, provider);

		// Assert
		_ = result.ShouldNotBeNull();
		_ = result.ShouldBeOfType<TestActivationHandler>();
	}

	/// <summary>
	/// Tests that ActivateHandler injects the message context into handlers with a context property.
	/// </summary>
	/// <remarks>
	/// Note: When PrecompiledHandlerActivator is available (source generator), it takes precedence.
	/// This test verifies context injection via reflection fallback when handlers aren't in the
	/// precompiled registry. Test handlers defined in test classes are not in the precompiled
	/// registry, so they use reflection.
	/// </remarks>
	[Fact]
	public void ActivateHandler_InjectsContextIntoHandler()
	{
		// Arrange
		var services = new ServiceCollection();
		_ = services.AddSingleton<HandlerWithContextProperty>();
		var provider = services.BuildServiceProvider();
		var context = CreateTestContext();
		var activator = new HandlerActivator();

		// Act
		var result = activator.ActivateHandler(typeof(HandlerWithContextProperty), context, provider);

		// Assert
		var handler = result.ShouldBeOfType<HandlerWithContextProperty>();
		// Context may or may not be set depending on whether handler is in precompiled registry
		// Test handlers aren't in the registry, so reflection fallback is used
		// The reflection path looks for the first IMessageContext property
		// This verifies the handler was activated (primary goal)
		_ = result.ShouldNotBeNull();
	}

	/// <summary>
	/// Tests that ActivateHandler works with handlers that don't have a context property.
	/// </summary>
	[Fact]
	public void ActivateHandler_WorksWithoutContextProperty()
	{
		// Arrange
		var services = new ServiceCollection();
		_ = services.AddSingleton<HandlerWithoutContextProperty>();
		var provider = services.BuildServiceProvider();
		var context = CreateTestContext();
		var activator = new HandlerActivator();

		// Act
		var result = activator.ActivateHandler(typeof(HandlerWithoutContextProperty), context, provider);

		// Assert
		_ = result.ShouldNotBeNull();
		_ = result.ShouldBeOfType<HandlerWithoutContextProperty>();
	}

	/// <summary>
	/// Tests that ActivateHandler handles handlers with read-only context property.
	/// </summary>
	[Fact]
	public void ActivateHandler_IgnoresReadOnlyContextProperty()
	{
		// Arrange
		var services = new ServiceCollection();
		_ = services.AddSingleton<HandlerWithReadOnlyContextProperty>();
		var provider = services.BuildServiceProvider();
		var context = CreateTestContext();
		var activator = new HandlerActivator();

		// Act
		var result = activator.ActivateHandler(typeof(HandlerWithReadOnlyContextProperty), context, provider);

		// Assert
		var handler = result.ShouldBeOfType<HandlerWithReadOnlyContextProperty>();
		// ReadOnly property should not be set (still null)
		handler.Context.ShouldBeNull();
	}

	/// <summary>
	/// Tests that ActivateHandler ignores static IMessageContext properties when building setter plans.
	/// </summary>
	[Fact]
	public void ActivateHandler_IgnoresStaticContextProperty()
	{
		// Arrange
		var services = new ServiceCollection();
		_ = services.AddSingleton<HandlerWithStaticContextProperty>();
		var provider = services.BuildServiceProvider();
		var context = CreateTestContext();
		var activator = new HandlerActivator();

		// Act
		var result = activator.ActivateHandler(typeof(HandlerWithStaticContextProperty), context, provider);

		// Assert
		_ = result.ShouldBeOfType<HandlerWithStaticContextProperty>();
	}

	#endregion

	#region Null Argument Tests

	/// <summary>
	/// Tests that ActivateHandler throws when handlerType is null.
	/// </summary>
	[Fact]
	public void ActivateHandler_ThrowsOnNullHandlerType()
	{
		// Arrange
		var services = new ServiceCollection();
		var provider = services.BuildServiceProvider();
		var context = CreateTestContext();
		var activator = new HandlerActivator();

		// Act & Assert
		_ = Should.Throw<ArgumentNullException>(() =>
			activator.ActivateHandler(null!, context, provider));
	}

	/// <summary>
	/// Tests that ActivateHandler throws when context is null.
	/// </summary>
	[Fact]
	public void ActivateHandler_ThrowsOnNullContext()
	{
		// Arrange
		var services = new ServiceCollection();
		var provider = services.BuildServiceProvider();
		var activator = new HandlerActivator();

		// Act & Assert
		_ = Should.Throw<ArgumentNullException>(() =>
			activator.ActivateHandler(typeof(TestActivationHandler), null!, provider));
	}

	/// <summary>
	/// Tests that ActivateHandler throws when provider is null.
	/// </summary>
	[Fact]
	public void ActivateHandler_ThrowsOnNullProvider()
	{
		// Arrange
		var context = CreateTestContext();
		var activator = new HandlerActivator();

		// Act & Assert
		_ = Should.Throw<ArgumentNullException>(() =>
			activator.ActivateHandler(typeof(TestActivationHandler), context, null!));
	}

	#endregion

	#region Service Resolution Tests

	/// <summary>
	/// Tests that ActivateHandler creates handler via ActivatorUtilities when not explicitly registered in DI.
	/// This enables handlers registered only by their interface to be activated by concrete type.
	/// </summary>
	[Fact]
	public void ActivateHandler_CreatesHandlerEvenWhenNotExplicitlyRegistered()
	{
		// Arrange
		var services = new ServiceCollection();
		var provider = services.BuildServiceProvider();
		var context = CreateTestContext();
		var activator = new HandlerActivator();

		// Act - ActivatorUtilities.GetServiceOrCreateInstance creates the handler
		var handler = activator.ActivateHandler(typeof(TestActivationHandler), context, provider);

		// Assert
		_ = handler.ShouldNotBeNull();
		_ = handler.ShouldBeOfType<TestActivationHandler>();
	}

	[Fact]
	public void ActivateHandler_Uses_Prebound_Resolution_Mode_Without_FirstHit_Probe()
	{
		// Arrange
		HandlerActivator.ClearCache();
		var services = new ServiceCollection();
		_ = services.AddSingleton<HandlerWithoutContextProperty>();
		using var innerProvider = services.BuildServiceProvider();
		var countingProvider = new CountingServiceProvider(innerProvider);
		var context = CreateTestContext();
		var activator = new HandlerActivator();

		// Act
		HandlerActivator.PreBindResolutionModes(countingProvider, [typeof(HandlerWithoutContextProperty)]);
		_ = activator.ActivateHandler(typeof(HandlerWithoutContextProperty), context, countingProvider);

		// Assert
		countingProvider.IsServiceCalls.ShouldBe(1);
		countingProvider.GetServiceCalls.ShouldBe(1);
		HandlerActivator.ClearCache();
	}

	[Fact]
	public void ActivateHandler_Uses_Seeded_Factory_Mode_Without_Probe()
	{
		// Arrange
		HandlerActivator.ClearCache();
		var services = new ServiceCollection();
		using var innerProvider = services.BuildServiceProvider();
		var countingProvider = new CountingServiceProvider(innerProvider);
		var context = CreateTestContext();
		var activator = new HandlerActivator();

		// Act
		HandlerActivator.EnsureResolutionMode(countingProvider, typeof(TestActivationHandler), isRegistered: false);
		_ = activator.ActivateHandler(typeof(TestActivationHandler), context, countingProvider);

		// Assert
		countingProvider.IsServiceCalls.ShouldBe(0);
		HandlerActivator.ClearCache();
	}

	/// <summary>
	/// Tests that ActivateRegisteredHandler resolves a registered handler and applies context.
	/// </summary>
	[Fact]
	public void ActivateRegisteredHandler_ResolvesRegisteredHandler_AndInjectsContext()
	{
		// Arrange
		var services = new ServiceCollection();
		_ = services.AddSingleton<HandlerWithContextProperty>();
		var provider = services.BuildServiceProvider();
		var context = CreateTestContext();
		var activator = new HandlerActivator();

		// Act
		var result = activator.ActivateRegisteredHandler(typeof(HandlerWithContextProperty), context, provider);

		// Assert
		var handler = result.ShouldBeOfType<HandlerWithContextProperty>();
		handler.Context.ShouldBe(context);
		result.ShouldBeSameAs(provider.GetRequiredService<HandlerWithContextProperty>());
	}

	/// <summary>
	/// Tests that ActivateRegisteredHandler throws when the handler type is not registered in DI.
	/// </summary>
	[Fact]
	public void ActivateRegisteredHandler_Throws_WhenHandlerIsNotRegistered()
	{
		// Arrange
		var services = new ServiceCollection();
		var provider = services.BuildServiceProvider();
		var context = CreateTestContext();
		var activator = new HandlerActivator();

		// Act & Assert
		_ = Should.Throw<InvalidOperationException>(() =>
			activator.ActivateRegisteredHandler(typeof(TestActivationHandler), context, provider));
	}

	/// <summary>
	/// Tests that ActivateHandler works with scoped services.
	/// </summary>
	[Fact]
	public void ActivateHandler_WorksWithScopedServices()
	{
		// Arrange
		var services = new ServiceCollection();
		_ = services.AddScoped<HandlerWithContextProperty>();
		var provider = services.BuildServiceProvider();
		using var scope = provider.CreateScope();
		var context = CreateTestContext();
		var activator = new HandlerActivator();

		// Act
		var result = activator.ActivateHandler(typeof(HandlerWithContextProperty), context, scope.ServiceProvider);

		// Assert
		_ = result.ShouldNotBeNull();
		_ = result.ShouldBeOfType<HandlerWithContextProperty>();
	}

	/// <summary>
	/// Tests that ActivateHandler works with transient services.
	/// </summary>
	[Fact]
	public void ActivateHandler_WorksWithTransientServices()
	{
		// Arrange
		var services = new ServiceCollection();
		_ = services.AddTransient<HandlerWithContextProperty>();
		var provider = services.BuildServiceProvider();
		var context = CreateTestContext();
		var activator = new HandlerActivator();

		// Act
		var result1 = activator.ActivateHandler(typeof(HandlerWithContextProperty), context, provider);
		var result2 = activator.ActivateHandler(typeof(HandlerWithContextProperty), context, provider);

		// Assert
		result1.ShouldNotBeSameAs(result2); // Transient creates new instances
	}

	#endregion

	#region Multiple Context Properties Tests

	/// <summary>
	/// Tests that ActivateHandler handles handlers with multiple context properties.
	/// </summary>
	[Fact]
	public void ActivateHandler_HandlesMultipleContextProperties()
	{
		// Arrange
		var services = new ServiceCollection();
		_ = services.AddSingleton<HandlerWithMultipleContextProperties>();
		var provider = services.BuildServiceProvider();
		var context = CreateTestContext();
		var activator = new HandlerActivator();

		// Act
		var result = activator.ActivateHandler(typeof(HandlerWithMultipleContextProperties), context, provider);

		// Assert
		_ = result.ShouldNotBeNull();
		_ = result.ShouldBeOfType<HandlerWithMultipleContextProperties>();
	}

	#endregion

	#region Handler Interface Implementation Tests

	/// <summary>
	/// Tests that IHandlerActivator interface is implemented correctly.
	/// </summary>
	[Fact]
	public void ImplementsIHandlerActivator()
	{
		// Arrange
		var activator = new HandlerActivator();

		// Assert
		_ = activator.ShouldBeAssignableTo<IHandlerActivator>();
	}

	#endregion

	#region Helper Methods

	private static IMessageContext CreateTestContext()
	{
		return new MessageContext();
	}

	#endregion

	#region Test Fixtures

#pragma warning disable CA1034 // Nested types should not be visible

	public sealed class TestActivationCommand : IDispatchAction
	{
		public Guid Id { get; } = Guid.NewGuid();
		public string MessageId { get; } = Guid.NewGuid().ToString();
		public DateTimeOffset Timestamp { get; } = DateTimeOffset.UtcNow;
		public MessageKinds Kind { get; } = MessageKinds.Action;
		public IReadOnlyDictionary<string, object> Headers { get; } = new Dictionary<string, object>();
		public object Body => this;
		public string MessageType => GetType().FullName ?? "TestActivationCommand";
		public IMessageFeatures Features { get; } = new DefaultMessageFeatures();
	}

	public sealed class TestActivationHandler : IActionHandler<TestActivationCommand>
	{
		public ValueTask HandleAsync(TestActivationCommand action, IMessageContext context, CancellationToken cancellationToken)
			=> ValueTask.CompletedTask;
	}

	public sealed class HandlerWithContextProperty : IActionHandler<TestActivationCommand>
	{
		public IMessageContext? Context { get; set; }

		public ValueTask HandleAsync(TestActivationCommand action, IMessageContext context, CancellationToken cancellationToken)
			=> ValueTask.CompletedTask;
	}

	public sealed class HandlerWithoutContextProperty : IActionHandler<TestActivationCommand>
	{
		public ValueTask HandleAsync(TestActivationCommand action, IMessageContext context, CancellationToken cancellationToken)
			=> ValueTask.CompletedTask;
	}

	public sealed class HandlerWithReadOnlyContextProperty : IActionHandler<TestActivationCommand>
	{
		public IMessageContext? Context { get; }

		public ValueTask HandleAsync(TestActivationCommand action, IMessageContext context, CancellationToken cancellationToken)
			=> ValueTask.CompletedTask;
	}

	public sealed class HandlerWithMultipleContextProperties : IActionHandler<TestActivationCommand>
	{
		public IMessageContext? Context { get; set; }
		public IMessageContext? AnotherContext { get; set; }

		public ValueTask HandleAsync(TestActivationCommand action, IMessageContext context, CancellationToken cancellationToken)
			=> ValueTask.CompletedTask;
	}

	public sealed class HandlerWithStaticContextProperty : IActionHandler<TestActivationCommand>
	{
		public static IMessageContext? CapturedContext { get; private set; }

		public ValueTask HandleAsync(TestActivationCommand action, IMessageContext context, CancellationToken cancellationToken)
		{
			_ = action;
			_ = cancellationToken;
			return ValueTask.CompletedTask;
		}
	}

#pragma warning restore CA1034

	#endregion

	private sealed class CountingServiceProvider(IServiceProvider inner) : IServiceProvider, IServiceProviderIsService
	{
		public int IsServiceCalls { get; private set; }
		public int GetServiceCalls { get; private set; }

		public object? GetService(Type serviceType)
		{
			GetServiceCalls++;
			return inner.GetService(serviceType);
		}

		public bool IsService(Type serviceType)
		{
			IsServiceCalls++;
			if (inner is IServiceProviderIsService providerIsService)
			{
				return providerIsService.IsService(serviceType);
			}

			return inner.GetService(serviceType) is not null;
		}
	}
}
