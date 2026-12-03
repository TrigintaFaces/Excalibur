// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Exceptions;
using Excalibur.Dispatch.Messaging;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Tests.Messaging;

/// <summary>
/// The missing-handler exception is read by someone whose handler was not registered -- often because
/// trimming removed what an assembly scan would have found. It must point at the generated registration
/// first and name the handler interface with the right arity for the message.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
public sealed class MissingHandlerMessageShould
{
	[Fact]
	public async Task LeadWithTheGeneratedRegistration()
	{
		var exception = await DispatchWithNoHandler(d => d.DispatchAsync(new VoidAction(), CancellationToken.None).AsTask());

		exception.Message.ShouldContain("AddDiscoveredHandlers()");
		exception.Message.IndexOf("AddDiscoveredHandlers()", StringComparison.Ordinal)
			.ShouldBeLessThan(exception.Message.IndexOf("AddHandlersFromAssembly", StringComparison.Ordinal));
	}

	[Fact]
	public async Task NameBothHandlerShapesWhenTheBusCannotKnowTheResultType()
	{
		// The direct local path reaches the bus untyped. It cannot name the result type without reflecting over the
		// message, so it names both shapes rather than only the one-argument interface it used to suggest.
		var exception = await DispatchWithNoHandler(d => d.DispatchAsync<ResultAction, int>(new ResultAction(), CancellationToken.None).AsTask());

		exception.Message.ShouldContain("IActionHandler<ResultAction>");
		exception.Message.ShouldContain("IActionHandler<ResultAction, TResult>");
	}

	[Fact]
	public void NameTheTwoArgumentInterfaceWhenTheResultTypeIsKnown()
	{
		var message = LocalMessageBus.CreateMissingHandlerException(typeof(ResultAction), typeof(int)).Message;

		message.ShouldContain("IActionHandler<ResultAction, Int32>");
		message.ShouldContain("AddDiscoveredHandlers()");
	}

	[Fact]
	public void NameOnlyTheOneArgumentInterfaceWhenTheActionIsKnownToReturnNothing()
	{
		var message = LocalMessageBus.CreateMissingHandlerException(typeof(VoidAction), resultType: null).Message;

		message.ShouldContain("IActionHandler<VoidAction>");
		message.ShouldNotContain("IActionHandler<VoidAction,");
	}

	private static async Task<HandlerNotRegisteredException> DispatchWithNoHandler(Func<IDispatcher, Task> dispatch)
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddDispatch(_ => { });
		await using var provider = services.BuildServiceProvider();

		return await Should.ThrowAsync<HandlerNotRegisteredException>(() =>
			dispatch(provider.GetRequiredService<IDispatcher>()));
	}

	internal sealed record VoidAction : IDispatchAction;

	internal sealed record ResultAction : IDispatchAction<int>;
}
