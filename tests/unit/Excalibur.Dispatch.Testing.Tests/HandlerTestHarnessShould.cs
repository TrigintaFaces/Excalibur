// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Testing;

namespace Excalibur.Dispatch.Testing.Tests;

[Trait("Category", "Unit")]
[Trait(TraitNames.Component, TestComponents.Testing)]
public sealed class HandlerTestHarnessShould
{
	#region ConfigureServices

	[Fact]
	public void ReturnSelfFromConfigureServices()
	{
		var harness = new HandlerTestHarness<TestVoidHandler>();
		var returned = harness.ConfigureServices(_ => { });
		returned.ShouldBeSameAs(harness);
	}

	[Fact]
	public void ThrowOnNullConfigureServices()
	{
		var harness = new HandlerTestHarness<TestVoidHandler>();
		Should.Throw<ArgumentNullException>(() => harness.ConfigureServices(null!));
	}

	[Fact]
	public void ThrowWhenConfigureServicesCalledAfterBuild()
	{
		var harness = new HandlerTestHarness<TestVoidHandler>();
		_ = harness.Handler; // triggers build
		Should.Throw<InvalidOperationException>(() => harness.ConfigureServices(_ => { }));
	}

	[Fact]
	public async Task ThrowWhenConfigureServicesCalledAfterDispose()
	{
		var harness = new HandlerTestHarness<TestVoidHandler>();
		await harness.DisposeAsync();
		Should.Throw<ObjectDisposedException>(() => harness.ConfigureServices(_ => { }));
	}

	#endregion

	#region Handler property

	[Fact]
	public void ResolveHandlerInstance()
	{
		var harness = new HandlerTestHarness<TestVoidHandler>();
		harness.Handler.ShouldNotBeNull();
		harness.Handler.ShouldBeOfType<TestVoidHandler>();
	}

	[Fact]
	public async Task ThrowOnHandlerAccessAfterDispose()
	{
		var harness = new HandlerTestHarness<TestVoidHandler>();
		await harness.DisposeAsync();
		Should.Throw<ObjectDisposedException>(() => _ = harness.Handler);
	}

	#endregion

	#region Services property

	[Fact]
	public void ExposeServiceProvider()
	{
		var harness = new HandlerTestHarness<TestVoidHandler>();
		harness.Services.ShouldNotBeNull();
	}

	[Fact]
	public async Task ThrowOnServicesAccessAfterDispose()
	{
		var harness = new HandlerTestHarness<TestVoidHandler>();
		await harness.DisposeAsync();
		Should.Throw<ObjectDisposedException>(() => _ = harness.Services);
	}

	#endregion

	#region HandleAsync (void)

	[Fact]
	public async Task HandleVoidAction()
	{
		// Use shared state to verify handler was called, since Handler is transient
		var handled = new SharedState();
		var harness = new HandlerTestHarness<TestVoidHandlerWithSharedState>()
			.ConfigureServices(s => s.AddSingleton(handled));
		await harness.HandleAsync(new TestVoidAction());
		handled.WasCalled.ShouldBeTrue();
	}

	[Fact]
	public async Task ThrowOnNullVoidAction()
	{
		var harness = new HandlerTestHarness<TestVoidHandler>();
		await Should.ThrowAsync<ArgumentNullException>(() =>
			harness.HandleAsync<TestVoidAction>(null!));
	}

	[Fact]
	public async Task ThrowWhenHandlerDoesNotImplementVoidAction()
	{
		var harness = new HandlerTestHarness<TestVoidHandler>();
		await Should.ThrowAsync<InvalidOperationException>(() =>
			harness.HandleAsync(new UnhandledAction()));
	}

	#endregion

	#region HandleAsync (with result)

	[Fact]
	public async Task HandleActionWithResult()
	{
		var harness = new HandlerTestHarness<TestResultHandler>();
		var result = await harness.HandleAsync<TestResultAction, string>(new TestResultAction());
		result.ShouldBe("test-result");
	}

	[Fact]
	public async Task ThrowOnNullResultAction()
	{
		var harness = new HandlerTestHarness<TestResultHandler>();
		await Should.ThrowAsync<ArgumentNullException>(() =>
			harness.HandleAsync<TestResultAction, string>(null!));
	}

	[Fact]
	public async Task ThrowWhenHandlerDoesNotImplementResultAction()
	{
		var harness = new HandlerTestHarness<TestVoidHandler>();
		await Should.ThrowAsync<InvalidOperationException>(() =>
			harness.HandleAsync<TestResultAction, string>(new TestResultAction()));
	}

	#endregion

	#region CreateContextBuilder

	[Fact]
	public void CreateContextBuilder()
	{
		var harness = new HandlerTestHarness<TestVoidHandler>();
		var builder = harness.CreateContextBuilder();
		builder.ShouldNotBeNull();
		builder.ShouldBeOfType<MessageContextBuilder>();
	}

	#endregion

	#region Dispose

	[Fact]
	public async Task DisposeCleanlyWhenNotBuilt()
	{
		var harness = new HandlerTestHarness<TestVoidHandler>();
		await harness.DisposeAsync();
	}

	[Fact]
	public async Task DisposeCleanlyWhenBuilt()
	{
		var harness = new HandlerTestHarness<TestVoidHandler>();
		_ = harness.Handler;
		await harness.DisposeAsync();
	}

	[Fact]
	public async Task AllowDoubleDispose()
	{
		var harness = new HandlerTestHarness<TestVoidHandler>();
		_ = harness.Handler;
		await harness.DisposeAsync();
		await harness.DisposeAsync();
	}

	#endregion

	#region Custom service registration

	[Fact]
	public void ResolveCustomRegisteredService()
	{
		var harness = new HandlerTestHarness<TestHandlerWithDep>()
			.ConfigureServices(s => s.AddSingleton<ITestDependency, TestDependency>());

		harness.Handler.Dependency.ShouldNotBeNull();
	}

	#endregion

	#region Test doubles

	private sealed class TestVoidAction : IDispatchAction;
	private sealed class TestResultAction : IDispatchAction<string>;
	private sealed class UnhandledAction : IDispatchAction;

	private sealed class SharedState
	{
		public bool WasCalled { get; set; }
	}

	// ALL FOUR handlers below implement IInvocableHandler, and it is load-bearing rather than
	// decorative. They are PRIVATE NESTED types, which the source generator cannot name in generated
	// code -- generated code is a separate file and C# gives it no way to name a type private to
	// another type. IInvocableHandler is the framework's own documented escape hatch for exactly this
	// case, offered by name in the exception these fixtures used to throw.
	//
	// Private nesting is kept DELIBERATELY: it is the condition that exercises the generator's skip
	// path, so widening the visibility would delete the thing under test rather than fix it.
	//
	// All four, not just the one the exception named: LocalMessageBus.ValidateInvocationMetadata
	// reports only the FIRST handler it validates, so fixing the named one surfaces the next
	// immediately. Measured -- the failure named TestVoidHandler and nine arms in the SIBLING class
	// DispatchTestHarnessShould were failing, because the harness validates every registered handler
	// when it builds its provider.
	private sealed class TestVoidHandler : IActionHandler<TestVoidAction>, IInvocableHandler
	{
		public bool Handled { get; private set; }

		public ValueTask HandleAsync(TestVoidAction action, IMessageContext context, CancellationToken cancellationToken)
		{
			Handled = true;
			return ValueTask.CompletedTask;
		}

		public async ValueTask<object?> InvokeAsync(IDispatchMessage message, IMessageContext context, CancellationToken cancellationToken)
		{
			ArgumentNullException.ThrowIfNull(message);
			if (message is not TestVoidAction action)
			{
				throw new InvalidOperationException($"{nameof(TestVoidHandler)} does not support '{message.GetType()}'.");
			}

			await HandleAsync(action, context, cancellationToken).ConfigureAwait(false);
			return null;
		}
	}

	private sealed class TestVoidHandlerWithSharedState(SharedState state) : IActionHandler<TestVoidAction>, IInvocableHandler
	{
		public ValueTask HandleAsync(TestVoidAction action, IMessageContext context, CancellationToken cancellationToken)
		{
			state.WasCalled = true;
			return ValueTask.CompletedTask;
		}

		public async ValueTask<object?> InvokeAsync(IDispatchMessage message, IMessageContext context, CancellationToken cancellationToken)
		{
			ArgumentNullException.ThrowIfNull(message);
			if (message is not TestVoidAction action)
			{
				throw new InvalidOperationException($"{nameof(TestVoidHandlerWithSharedState)} does not support '{message.GetType()}'.");
			}

			await HandleAsync(action, context, cancellationToken).ConfigureAwait(false);
			return null;
		}
	}

	private sealed class TestResultHandler : IActionHandler<TestResultAction, string>, IInvocableHandler
	{
		public ValueTask<string> HandleAsync(TestResultAction action, IMessageContext context, CancellationToken cancellationToken)
		{
			return ValueTask.FromResult("test-result");
		}

		// Returns the RESULT rather than null: this is the two-parameter handler shape, and an invoker
		// that discarded the value would make a result-returning handler indistinguishable from a void
		// one to everything downstream.
		public async ValueTask<object?> InvokeAsync(IDispatchMessage message, IMessageContext context, CancellationToken cancellationToken)
		{
			ArgumentNullException.ThrowIfNull(message);
			if (message is not TestResultAction action)
			{
				throw new InvalidOperationException($"{nameof(TestResultHandler)} does not support '{message.GetType()}'.");
			}

			return await HandleAsync(action, context, cancellationToken).ConfigureAwait(false);
		}
	}

	private interface ITestDependency
	{
		string Value { get; }
	}

	private sealed class TestDependency : ITestDependency
	{
		public string Value => "dep-value";
	}

	private sealed class TestHandlerWithDep(ITestDependency dependency) : IActionHandler<TestVoidAction>, IInvocableHandler
	{
		public ITestDependency Dependency { get; } = dependency;

		public ValueTask HandleAsync(TestVoidAction action, IMessageContext context, CancellationToken cancellationToken)
			=> ValueTask.CompletedTask;

		public async ValueTask<object?> InvokeAsync(IDispatchMessage message, IMessageContext context, CancellationToken cancellationToken)
		{
			ArgumentNullException.ThrowIfNull(message);
			if (message is not TestVoidAction action)
			{
				throw new InvalidOperationException($"{nameof(TestHandlerWithDep)} does not support '{message.GetType()}'.");
			}

			await HandleAsync(action, context, cancellationToken).ConfigureAwait(false);
			return null;
		}
	}

	#endregion
}
