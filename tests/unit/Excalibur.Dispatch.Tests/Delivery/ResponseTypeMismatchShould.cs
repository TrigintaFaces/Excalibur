// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Messaging;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Tests.Delivery;

/// <summary>
/// A typed dispatch whose produced response is not a <c>TResponse</c> is a contract violation, and every
/// dispatch path reports it the same way: <see cref="InvalidOperationException"/> naming both types. No path
/// may return <c>Succeeded</c> with <c>default(TResponse)</c>, which a caller cannot tell from a real zero.
/// Each mismatch arm has a liveness partner on the same path with a correctly typed response.
/// </summary>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Core)]
public sealed class ResponseTypeMismatchShould
{
	public ResponseTypeMismatchShould()
	{
		Excalibur.Dispatch.Delivery.Handlers.PrecompiledDirectDispatchRegistry.RegisterActionHandler<TwoFaced, StringHandler, string>();
		Excalibur.Dispatch.Delivery.Handlers.PrecompiledDirectDispatchRegistry.RegisterActionHandler<Count, CountHandler, int>();
		Excalibur.Dispatch.Delivery.Handlers.PrecompiledDirectDispatchRegistry.RegisterActionHandler<Name, NullNameHandler, string?>();
	}

	// A message that declares two response types; its registered handler produces the string one.
	internal sealed class TwoFaced : IDispatchAction<int>, IDispatchAction<string>;

	internal sealed class StringHandler : IActionHandler<TwoFaced, string>
	{
		public ValueTask<string> HandleAsync(TwoFaced action, IMessageContext context, CancellationToken cancellationToken) => ValueTask.FromResult("text");
	}

	internal sealed class Count : IDispatchAction<int>;

	internal sealed class CountHandler : IActionHandler<Count, int>
	{
		public ValueTask<int> HandleAsync(Count action, IMessageContext context, CancellationToken cancellationToken) => ValueTask.FromResult(42);
	}

	internal sealed class Name : IDispatchAction<string?>;

	internal sealed class NullNameHandler : IActionHandler<Name, string?>
	{
		public ValueTask<string?> HandleAsync(Name action, IMessageContext context, CancellationToken cancellationToken) => ValueTask.FromResult<string?>(null);
	}

	// Forces the middleware pipeline path.
	internal sealed class PassThrough : IDispatchMiddleware
	{
		public DispatchMiddlewareStage? Stage => DispatchMiddlewareStage.Processing;

		public ValueTask<IMessageResult> InvokeAsync(
			IDispatchMessage message, IMessageContext context, DispatchRequestDelegate nextDelegate, CancellationToken cancellationToken)
			=> nextDelegate(message, context, cancellationToken);
	}

	// Short-circuits with a success result carrying a wrongly typed response, as a faulty cache could.
	internal sealed class WrongCachedResult : IDispatchMiddleware
	{
		public DispatchMiddlewareStage? Stage => DispatchMiddlewareStage.Processing;

		public ValueTask<IMessageResult> InvokeAsync(
			IDispatchMessage message, IMessageContext context, DispatchRequestDelegate nextDelegate, CancellationToken cancellationToken)
		{
			return new ValueTask<IMessageResult>(MessageResult.Success("cached-text"));
		}
	}

	[Fact]
	public async Task ThrowOnTheDirectLocalPath()
	{
		await using var provider = Build(withMiddleware: null);

		var ex = await Should.ThrowAsync<InvalidOperationException>(() =>
			provider.GetRequiredService<IDispatcher>().DispatchAsync<TwoFaced, int>(new TwoFaced(), new MessageContext(), CancellationToken.None).AsTask());

		ex.Message.ShouldContain(typeof(int).FullName!);
		ex.Message.ShouldContain(typeof(string).FullName!);
	}

	[Fact]
	public async Task ThrowOnTheDirectLocalPathWithoutAnExplicitContext()
	{
		await using var provider = Build(withMiddleware: null);

		_ = await Should.ThrowAsync<InvalidOperationException>(() =>
			provider.GetRequiredService<IDispatcher>().DispatchAsync<TwoFaced, int>(new TwoFaced(), CancellationToken.None).AsTask());
	}

	[Fact]
	public async Task ThrowOnThePipelinePath()
	{
		await using var provider = Build(withMiddleware: typeof(PassThrough));

		var ex = await Should.ThrowAsync<InvalidOperationException>(() =>
			provider.GetRequiredService<IDispatcher>().DispatchAsync<TwoFaced, int>(new TwoFaced(), new MessageContext(), CancellationToken.None).AsTask());

		ex.Message.ShouldContain(typeof(int).FullName!);
	}

	[Fact]
	public async Task ThrowWhenAMiddlewareShortCircuitsWithAWronglyTypedResult()
	{
		await using var provider = Build(withMiddleware: typeof(WrongCachedResult));

		_ = await Should.ThrowAsync<InvalidOperationException>(() =>
			provider.GetRequiredService<IDispatcher>().DispatchAsync<Count, int>(new Count(), new MessageContext(), CancellationToken.None).AsTask());
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task StillReturnACorrectlyTypedResponseOnEitherPath(bool pipeline)
	{
		await using var provider = Build(withMiddleware: pipeline ? typeof(PassThrough) : null);

		var result = await provider.GetRequiredService<IDispatcher>().DispatchAsync<Count, int>(
			new Count(), new MessageContext(), CancellationToken.None);

		result.Succeeded.ShouldBeTrue();
		result.ReturnValue.ShouldBe(42);
	}

	[Fact]
	public async Task ReturnANullResponseRatherThanAStaleResultLeftOnAReusedContext()
	{
		// Liveness for the strictness above: a handler legitimately returning null must neither throw nor
		// surface the previous dispatch's (differently typed) result held by the same context. The pipeline
		// path is covered by ReusedContextDispatchShould.
		await using var provider = Build(withMiddleware: null);
		var dispatcher = provider.GetRequiredService<IDispatcher>();
		var context = new MessageContext();
		(await dispatcher.DispatchAsync<Count, int>(new Count(), context, CancellationToken.None)).ReturnValue.ShouldBe(42);

		var result = await dispatcher.DispatchAsync<Name, string?>(new Name(), context, CancellationToken.None);

		result.Succeeded.ShouldBeTrue();
		result.ReturnValue.ShouldBeNull();
	}

	private static ServiceProvider Build(Type? withMiddleware)
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddTransient<IActionHandler<TwoFaced, string>, StringHandler>();
		_ = services.AddTransient<IActionHandler<Count, int>, CountHandler>();
		_ = services.AddTransient<IActionHandler<Name, string?>, NullNameHandler>();
		if (withMiddleware is not null)
		{
			_ = services.AddSingleton(typeof(IDispatchMiddleware), withMiddleware);
		}

		_ = services.AddDispatch(configure: null);
		return services.BuildServiceProvider();
	}
}
