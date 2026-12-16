// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Reflection;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Delivery.Handlers;

namespace Excalibur.Dispatch.Tests.DependencyInjection;

/// <summary>
/// Unit tests for handler registration via ServiceCollection extensions covering
/// single handler, multiple handlers, handler discovery, and handler lifecycle scenarios.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Dispatcher")]
[Trait("Priority", "0")]
public sealed class HandlerRegistrationShould : UnitTestBase
{
	#region Single Handler Registration Tests

	[Fact]
	public void RegisterSingleHandler_ViaAddDispatchHandlers_SuccessfullyRegistersHandler()
	{
		// Arrange
		var services = new ServiceCollection();

		// Act
		_ = services.AddDispatchHandlers();
		_ = services.AddTransient<IActionHandler<TestCommand>, TestCommandHandler>();

		var provider = services.BuildServiceProvider();
		var registry = provider.GetRequiredService<IHandlerRegistry>();

		// Assert
		var result = registry.TryGetHandler(typeof(TestCommand), out var entry);
		result.ShouldBeTrue();
		entry.MessageType.ShouldBe(typeof(TestCommand));
		entry.HandlerType.ShouldBe(typeof(TestCommandHandler));
	}

	[Fact]
	public void RegisterSingleHandler_ViaAddDispatch_SuccessfullyRegistersHandler()
	{
		// Arrange
		var services = new ServiceCollection();

		// Act
		_ = services.AddDispatch();
		_ = services.AddTransient<IActionHandler<TestCommand>, TestCommandHandler>();

		var provider = services.BuildServiceProvider();
		var registry = provider.GetRequiredService<IHandlerRegistry>();

		// Assert
		var result = registry.TryGetHandler(typeof(TestCommand), out var entry);
		result.ShouldBeTrue();
		entry.HandlerType.ShouldBe(typeof(TestCommandHandler));
	}

	[Fact]
	public void RegisterSingleHandlerWithResponse_SuccessfullySetsExpectsResponse()
	{
		// Arrange
		var services = new ServiceCollection();

		// Act
		_ = services.AddDispatchHandlers();
		_ = services.AddTransient<IActionHandler<TestQuery, TestQueryResult>, TestQueryHandler>();

		var provider = services.BuildServiceProvider();
		var registry = provider.GetRequiredService<IHandlerRegistry>();

		// Assert
		var result = registry.TryGetHandler(typeof(TestQuery), out var entry);
		result.ShouldBeTrue();
		entry.ExpectsResponse.ShouldBeTrue();
	}

	[Fact]
	public void RegisterSingleHandlerWithoutResponse_SetsExpectsResponseFalse()
	{
		// Arrange
		var services = new ServiceCollection();

		// Act
		_ = services.AddDispatchHandlers();
		_ = services.AddTransient<IActionHandler<TestCommand>, TestCommandHandler>();

		var provider = services.BuildServiceProvider();
		var registry = provider.GetRequiredService<IHandlerRegistry>();

		// Assert
		var result = registry.TryGetHandler(typeof(TestCommand), out var entry);
		result.ShouldBeTrue();
		entry.ExpectsResponse.ShouldBeFalse();
	}

	[Fact]
	public void RegisterSingleHandler_CanResolveHandlerFromDI()
	{
		// Arrange
		var services = new ServiceCollection();
		_ = services.AddDispatchHandlers();
		_ = services.AddTransient<IActionHandler<TestCommand>, TestCommandHandler>();

		var provider = services.BuildServiceProvider();

		// Act
		var handler = provider.GetService<IActionHandler<TestCommand>>();

		// Assert
		_ = handler.ShouldNotBeNull();
		_ = handler.ShouldBeOfType<TestCommandHandler>();
	}

	#endregion Single Handler Registration Tests

	#region Multiple Handler Registration Tests

	[Fact]
	public void RegisterMultipleHandlers_AllHandlersRegisteredSuccessfully()
	{
		// Arrange
		var services = new ServiceCollection();

		// Act
		_ = services.AddDispatchHandlers();
		_ = services.AddTransient<IActionHandler<TestCommand>, TestCommandHandler>();
		_ = services.AddTransient<IActionHandler<TestQuery, TestQueryResult>, TestQueryHandler>();
		_ = services.AddTransient<IEventHandler<TestEvent>, TestEventHandler>();

		var provider = services.BuildServiceProvider();
		var registry = provider.GetRequiredService<IHandlerRegistry>();

		// Assert
		var all = registry.GetAll();
		all.Count.ShouldBeGreaterThanOrEqualTo(3);

		registry.TryGetHandler(typeof(TestCommand), out var commandEntry).ShouldBeTrue();
		registry.TryGetHandler(typeof(TestQuery), out var queryEntry).ShouldBeTrue();
		registry.TryGetHandler(typeof(TestEvent), out var eventEntry).ShouldBeTrue();
	}

	[Fact]
	public void RegisterMultipleHandlers_MixedResponseTypes_CorrectlyConfigured()
	{
		// Arrange
		var services = new ServiceCollection();

		// Act
		_ = services.AddDispatchHandlers();
		_ = services.AddTransient<IActionHandler<TestCommand>, TestCommandHandler>();
		_ = services.AddTransient<IActionHandler<TestQuery, TestQueryResult>, TestQueryHandler>();

		var provider = services.BuildServiceProvider();
		var registry = provider.GetRequiredService<IHandlerRegistry>();

		// Assert
		_ = registry.TryGetHandler(typeof(TestCommand), out var commandEntry);
		commandEntry.ExpectsResponse.ShouldBeFalse();

		_ = registry.TryGetHandler(typeof(TestQuery), out var queryEntry);
		queryEntry.ExpectsResponse.ShouldBeTrue();
	}

	[Fact]
	public void RegisterMultipleHandlers_AllResolvableFromDI()
	{
		// Arrange
		var services = new ServiceCollection();
		_ = services.AddDispatchHandlers();
		_ = services.AddTransient<IActionHandler<TestCommand>, TestCommandHandler>();
		_ = services.AddTransient<IActionHandler<TestQuery, TestQueryResult>, TestQueryHandler>();

		var provider = services.BuildServiceProvider();

		// Act
		var commandHandler = provider.GetService<IActionHandler<TestCommand>>();
		var queryHandler = provider.GetService<IActionHandler<TestQuery, TestQueryResult>>();

		// Assert
		_ = commandHandler.ShouldNotBeNull();
		_ = queryHandler.ShouldNotBeNull();
	}

	[Fact]
	public void RegisterMultipleHandlers_SameMessageTypeTwice_LastRegistrationWins()
	{
		// Arrange
		var services = new ServiceCollection();

		// Act
		_ = services.AddDispatchHandlers();
		_ = services.AddTransient<IActionHandler<TestCommand>, TestCommandHandler>();
		_ = services.AddTransient<IActionHandler<TestCommand>, AlternateCommandHandler>();

		var provider = services.BuildServiceProvider();
		var registry = provider.GetRequiredService<IHandlerRegistry>();

		// Assert
		_ = registry.TryGetHandler(typeof(TestCommand), out var entry);
		entry.HandlerType.ShouldBe(typeof(AlternateCommandHandler));
	}

	[Fact]
	public void RegisterMultipleHandlers_DifferentMessageTypes_MaintainsSeparateEntries()
	{
		// Arrange
		var services = new ServiceCollection();

		// Act
		_ = services.AddDispatchHandlers();
		_ = services.AddTransient<IActionHandler<TestCommand>, TestCommandHandler>();
		_ = services.AddTransient<IActionHandler<AnotherCommand>, AnotherCommandHandler>();

		var provider = services.BuildServiceProvider();
		var registry = provider.GetRequiredService<IHandlerRegistry>();

		// Assert
		_ = registry.TryGetHandler(typeof(TestCommand), out var entry1);
		_ = registry.TryGetHandler(typeof(AnotherCommand), out var entry2);

		entry1.HandlerType.ShouldBe(typeof(TestCommandHandler));
		entry2.HandlerType.ShouldBe(typeof(AnotherCommandHandler));
	}

	#endregion Multiple Handler Registration Tests

	#region Handler Discovery Tests

	[Fact]
	public void AutoDiscoverHandlers_FromAssembly_SuccessfullyRegistersAllHandlers()
	{
		// Arrange
		var services = new ServiceCollection();
		var testAssembly = typeof(TestCommand).Assembly;

		// Act
		_ = services.AddDispatchHandlers(testAssembly);

		var provider = services.BuildServiceProvider();
		var registry = provider.GetRequiredService<IHandlerRegistry>();

		// Assert
		var all = registry.GetAll();
		all.Count.ShouldBeGreaterThan(0);
	}

	/// <summary>
	/// The SAFETY half of the arm directly above, and the only thing that binds the published claim that
	/// <c>AddDispatchHandlers</c> performs no implicit discovery.
	/// </summary>
	/// <remarks>
	/// The pairing is what makes either arm meaningful. This assembly is loaded, so it appears in
	/// <c>AppDomain.CurrentDomain.GetAssemblies()</c>, and the arm above proves it carries handlers that
	/// discovery finds when the assembly is PASSED. So an ambient scan inside the parameterless overload
	/// would register them here, and a non-empty registry is exactly that defect. Asserting only the
	/// positive arm would be satisfied by a method that scans everything.
	/// </remarks>
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void AutoDiscoverHandlers_NoAssembliesPassed_RegistersNothingFromLoadedAssemblies(bool nullRatherThanEmpty)
	{
		// Both cases go through the `params Assembly[]?` overload, which is where the documented
		// no-implicit-discovery claim lives. Calling AddDispatchHandlers() with NO argument binds the
		// parameterless overload instead -- a different method that scans nothing by construction -- so an
		// arm written that way asserts nothing about this claim.
		var thisAssembly = typeof(TestCommand).Assembly;

		// CONTROL, in the arm rather than beside it: passing this assembly must discover handlers in it.
		// Without this half the arm below is satisfied by discovery being broken outright, and by any
		// future state where this assembly stops carrying discoverable handlers -- at which point
		// "registry is empty" stops being evidence of anything and nothing would tell us.
		var withAssembly = new ServiceCollection();
		_ = withAssembly.AddDispatchHandlers(thisAssembly);
		withAssembly.BuildServiceProvider().GetRequiredService<IHandlerRegistry>().GetAll()
			.ShouldNotBeEmpty(
				"control: this assembly must contain handlers that explicit discovery finds, or the "
				+ "emptiness asserted below is not evidence that implicit discovery was skipped.");

		// Act -- same overload, same loaded assembly, but nothing passed.
		var services = new ServiceCollection();
		_ = services.AddDispatchHandlers(nullRatherThanEmpty ? null : Array.Empty<Assembly>());

		// Assert
		services.BuildServiceProvider().GetRequiredService<IHandlerRegistry>().GetAll()
			.ShouldBeEmpty(
				"AddDispatchHandlers must register only what it was given -- the service collection plus "
				+ "any assemblies passed explicitly. The control above proves this loaded assembly carries "
				+ "handlers discovery can find, so anything in the registry here arrived by implicit "
				+ "AppDomain discovery: what the method documents it does not do, and what a trimmed or "
				+ "serverless consumer is told they do not pay for at startup.");
	}

	[Fact]
	public void AutoDiscoverHandlers_FromMultipleAssemblies_SuccessfullyRegistersAllHandlers()
	{
		// Arrange
		var services = new ServiceCollection();
		var testAssembly = typeof(TestCommand).Assembly;
		var dispatchAssembly = typeof(IDispatcher).Assembly;

		// Act
		_ = services.AddDispatchHandlers(testAssembly, dispatchAssembly);

		var provider = services.BuildServiceProvider();
		var registry = provider.GetRequiredService<IHandlerRegistry>();

		// Assert
		var all = registry.GetAll();
		all.ShouldNotBeEmpty();
	}

	[Fact]
	public void AutoDiscoverHandlers_NullAssemblies_DoesNotThrow()
	{
		// Arrange
		var services = new ServiceCollection();

		// Act
		var exception = Record.Exception(() => services.AddDispatchHandlers(null));

		// Assert
		exception.ShouldBeNull();
	}

	[Fact]
	public void AutoDiscoverHandlers_EmptyAssemblyArray_DoesNotThrow()
	{
		// Arrange
		var services = new ServiceCollection();

		// Act
		var exception = Record.Exception(() => services.AddDispatchHandlers());

		// Assert
		exception.ShouldBeNull();
	}

	[Fact]
	public void AutoDiscoverHandlers_IgnoresAbstractHandlers()
	{
		// Arrange
		var services = new ServiceCollection();
		var testAssembly = typeof(AbstractTestHandler).Assembly;

		// Act
		_ = services.AddDispatchHandlers(testAssembly);

		var provider = services.BuildServiceProvider();
		var registry = provider.GetRequiredService<IHandlerRegistry>();

		// Assert - AbstractTestHandler should not be registered
		// Only concrete handlers should be discovered
		var all = registry.GetAll();
		all.ShouldNotContain(e => e.HandlerType == typeof(AbstractTestHandler));
	}

	#endregion Handler Discovery Tests

	#region Ambiguous Handler Scan Tests

	[Fact]
	public void AutoDiscoverHandlers_TwoHandlersForOneActionType_RecordsAmbiguousHandlerFinding()
	{
		// Safety arm: TestCommandHandler and AlternateCommandHandler both implement
		// IActionHandler<TestCommand> in this test assembly, so the scan must record the collision
		// instead of silently picking a winner.
		var services = new ServiceCollection();
		var testAssembly = typeof(TestCommand).Assembly;

		_ = services.AddDispatchHandlers(testAssembly);

		var provider = services.BuildServiceProvider();
		var findings = provider.GetServices<AmbiguousHandlerScanFinding>().ToList();

		var finding = findings.ShouldHaveSingleItem(); // exactly one ambiguous message type in this assembly
		finding.MessageType.ShouldBe(typeof(TestCommand));
		finding.HandlerTypes.ShouldContain(typeof(TestCommandHandler));
		finding.HandlerTypes.ShouldContain(typeof(AlternateCommandHandler));
	}

	[Fact]
	public void AutoDiscoverHandlers_OneHandlerPerActionType_RecordsNoAmbiguousHandlerFinding()
	{
		// Liveness arm: AnotherCommand and TestQuery each have exactly one scanned handler
		// (AnotherCommandHandler, TestQueryHandler), so neither may appear as a finding even though
		// TestCommand elsewhere in the same assembly IS ambiguous.
		var services = new ServiceCollection();
		var testAssembly = typeof(TestCommand).Assembly;

		_ = services.AddDispatchHandlers(testAssembly);

		var provider = services.BuildServiceProvider();
		var findings = provider.GetServices<AmbiguousHandlerScanFinding>().ToList();

		findings.ShouldNotContain(f => f.MessageType == typeof(AnotherCommand));
		findings.ShouldNotContain(f => f.MessageType == typeof(TestQuery));
	}

	[Fact]
	public void AutoDiscoverHandlers_EventHandler_RecordsNoAmbiguousHandlerFinding()
	{
		// Liveness arm: TestEvent has an IEventHandler<TestEvent> registration. Fan-out for events is
		// legitimate, so the event interface must never surface as an ambiguity regardless of handler count.
		var services = new ServiceCollection();
		var testAssembly = typeof(TestCommand).Assembly;

		_ = services.AddDispatchHandlers(testAssembly);

		var provider = services.BuildServiceProvider();
		var findings = provider.GetServices<AmbiguousHandlerScanFinding>().ToList();

		findings.ShouldNotContain(f => f.MessageType == typeof(TestEvent));
	}

	#endregion Ambiguous Handler Scan Tests

	#region Handler Lifecycle Tests

	[Fact]
	public void RegisterHandler_AsTransient_CreatesNewInstanceEachTime()
	{
		// Arrange
		var services = new ServiceCollection();
		_ = services.AddDispatchHandlers();
		_ = services.AddTransient<IActionHandler<TestCommand>, TestCommandHandler>();

		var provider = services.BuildServiceProvider();

		// Act
		var handler1 = provider.GetService<IActionHandler<TestCommand>>();
		var handler2 = provider.GetService<IActionHandler<TestCommand>>();

		// Assert
		_ = handler1.ShouldNotBeNull();
		_ = handler2.ShouldNotBeNull();
		handler1.ShouldNotBeSameAs(handler2);
	}

	[Fact]
	public void RegisterHandler_AsSingleton_ReturnsSameInstance()
	{
		// Arrange
		var services = new ServiceCollection();
		_ = services.AddDispatchHandlers();
		_ = services.AddSingleton<IActionHandler<TestCommand>, TestCommandHandler>();

		var provider = services.BuildServiceProvider();

		// Act
		var handler1 = provider.GetService<IActionHandler<TestCommand>>();
		var handler2 = provider.GetService<IActionHandler<TestCommand>>();

		// Assert
		_ = handler1.ShouldNotBeNull();
		_ = handler2.ShouldNotBeNull();
		handler1.ShouldBeSameAs(handler2);
	}

	[Fact]
	public void RegisterHandler_AsScoped_ReturnsSameInstanceWithinScope()
	{
		// Arrange
		var services = new ServiceCollection();
		_ = services.AddDispatchHandlers();
		_ = services.AddScoped<IActionHandler<TestCommand>, TestCommandHandler>();

		var provider = services.BuildServiceProvider();

		// Act & Assert
		using (var scope1 = provider.CreateScope())
		{
			var handler1 = scope1.ServiceProvider.GetService<IActionHandler<TestCommand>>();
			var handler2 = scope1.ServiceProvider.GetService<IActionHandler<TestCommand>>();

			_ = handler1.ShouldNotBeNull();
			_ = handler2.ShouldNotBeNull();
			handler1.ShouldBeSameAs(handler2);
		}
	}

	[Fact]
	public void RegisterHandler_AsScoped_CreatesDifferentInstancesAcrossScopes()
	{
		// Arrange
		var services = new ServiceCollection();
		_ = services.AddDispatchHandlers();
		_ = services.AddScoped<IActionHandler<TestCommand>, TestCommandHandler>();

		var provider = services.BuildServiceProvider();

		// Act
		IActionHandler<TestCommand>? handler1;
		IActionHandler<TestCommand>? handler2;

		using (var scope1 = provider.CreateScope())
		{
			handler1 = scope1.ServiceProvider.GetService<IActionHandler<TestCommand>>();
		}

		using (var scope2 = provider.CreateScope())
		{
			handler2 = scope2.ServiceProvider.GetService<IActionHandler<TestCommand>>();
		}

		// Assert
		_ = handler1.ShouldNotBeNull();
		_ = handler2.ShouldNotBeNull();
		handler1.ShouldNotBeSameAs(handler2);
	}

	[Fact]
	public void AddDispatchHandlers_CanBeCalledMultipleTimes_WithoutError()
	{
		// Arrange
		var services = new ServiceCollection();

		// Act
		var exception = Record.Exception(() =>
		{
			_ = services.AddDispatchHandlers();
			_ = services.AddDispatchHandlers();
			_ = services.AddDispatchHandlers();
		});

		// Assert
		exception.ShouldBeNull();
	}

	#endregion Handler Lifecycle Tests

	#region Test Fixtures

	// Test message types
	internal sealed class TestCommand : IDispatchAction
	{ }

	internal sealed class AnotherCommand : IDispatchAction
	{ }

	// internal, not private, and EVERY handler and message fixture in this file is the same.
	//
	// A compiled invoker can only exist for a type the registering code can NAME, and the handler invoker
	// source generator emits a TOP-LEVEL file -- so a `private` nested type is nameable nowhere it could
	// matter and is skipped. The message bus validates the WHOLE registry when it is constructed, so one
	// un-named handler prevents any service provider in this assembly from being built.
	//
	// An earlier version of this comment claimed only this trio needed widening "because nothing
	// dispatches to the siblings". That was wrong, and the way it was wrong is worth keeping: the bus
	// throws on the FIRST handler it finds without an invoker, so the error message is a worklist of
	// exactly one. Counting the population from it undercounts by construction -- it named one handler,
	// then the next, then the next. The population comes from the source, not from the failure.
	internal sealed class TestQuery : IDispatchAction<TestQueryResult>
	{ }

	[MessageName("Test.HandlerRegistration.TestEvent")]
	internal sealed class TestEvent : IDomainEvent
	{
		public string EventId { get; init; } = Guid.NewGuid().ToString();
		public string AggregateId { get; init; } = Guid.NewGuid().ToString();
		public long Version { get; init; }
		public DateTimeOffset OccurredAt { get; init; } = DateTimeOffset.UtcNow;
		public IDictionary<string, object>? Metadata { get; init; }
	}

	// Test result type
	internal sealed class TestQueryResult
	{ }

	// Test handler implementations
	internal sealed class TestCommandHandler : IActionHandler<TestCommand>
	{
		public ValueTask HandleAsync(TestCommand action, IMessageContext context, CancellationToken cancellationToken) =>
			ValueTask.CompletedTask;
	}

	internal sealed class AlternateCommandHandler : IActionHandler<TestCommand>
	{
		public ValueTask HandleAsync(TestCommand action, IMessageContext context, CancellationToken cancellationToken) =>
			ValueTask.CompletedTask;
	}

	internal sealed class AnotherCommandHandler : IActionHandler<AnotherCommand>
	{
		public ValueTask HandleAsync(AnotherCommand action, IMessageContext context, CancellationToken cancellationToken) =>
			ValueTask.CompletedTask;
	}

	internal sealed class TestQueryHandler : IActionHandler<TestQuery, TestQueryResult>
	{
		public ValueTask<TestQueryResult> HandleAsync(TestQuery action, IMessageContext context, CancellationToken cancellationToken) =>
			ValueTask.FromResult(new TestQueryResult());
	}

	internal sealed class TestEventHandler : IEventHandler<TestEvent>
	{
		public ValueTask HandleAsync(TestEvent @event, IMessageContext context, CancellationToken cancellationToken) =>
			ValueTask.CompletedTask;
	}

	private abstract class AbstractTestHandler : IActionHandler<TestCommand>
	{
		public abstract ValueTask HandleAsync(TestCommand action, IMessageContext context, CancellationToken cancellationToken);
	}

	#endregion Test Fixtures
}