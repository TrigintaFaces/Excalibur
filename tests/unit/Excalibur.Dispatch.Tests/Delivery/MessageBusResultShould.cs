// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Tests.Helpers;

using Excalibur.Dispatch.Delivery.Handlers;
using Excalibur.Dispatch.Features;
using Excalibur.Dispatch.Configuration;
using Excalibur.Dispatch.Routing;
using Excalibur.Dispatch.Transport;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

using Tests.Shared.TestFakes;

namespace Excalibur.Dispatch.Tests.Delivery;

/// <summary>
/// A bus reports its outcome on the result <see cref="IMessageBus.PublishAsync(IDispatchAction, IMessageContext, CancellationToken)" />
/// returns: an action's reply reaches the dispatch result, and a failed publish becomes a failed dispatch, through the
/// real bus registration.
/// </summary>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Core)]
public sealed class MessageBusResultShould
{
	public MessageBusResultShould() =>
		// These arms construct FinalDispatchHandler by hand, so no generated registration has run for
		// Lookup's result type. A remote bus resolves the result contract BEFORE it publishes — failing on a
		// missing contract before the send rather than after it — so without this the action is never
		// published and the arm sees a configuration error instead of the bus's own outcome. A host gets
		// this registration from the generated registry; DispatcherShould registers it the same way.
		ResultFactoryRegistry.RegisterFactory<int>();

	internal sealed class Lookup : IDispatchAction<int>;

	internal sealed class Notice : IDispatchEvent;

	internal sealed class ReplyingBus(IMessageResult reply) : IMessageBus
	{
		public ValueTask<IMessageResult> PublishAsync(IDispatchAction action, IMessageContext context, CancellationToken cancellationToken) =>
			new(reply);

		public ValueTask<IMessageResult> PublishAsync(IDispatchEvent evt, IMessageContext context, CancellationToken cancellationToken) =>
			new(reply);

		public ValueTask<IMessageResult> PublishAsync(IDispatchDocument doc, IMessageContext context, CancellationToken cancellationToken) =>
			new(reply);
	}

	[Fact]
	public async Task CarryTheBusReplyToTheDispatchResult()
	{
		var result = await HandleAsync(new Lookup(), MessageResult.Success(7));

		result.Succeeded.ShouldBeTrue();
		result.ShouldBeAssignableTo<IMessageResult<int>>().ReturnValue.ShouldBe(7);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task ReturnAFailedPublishAsTheDispatchResult(bool evt)
	{
		var failure = MessageResult.Failed("broker refused the message");

		var result = await HandleAsync(evt ? new Notice() : new Lookup(), failure);

		result.Succeeded.ShouldBeFalse("a bus that reports a failed publish must not be read as a delivered message");
		result.ErrorMessage.ShouldBe("broker refused the message");
	}

	[Fact]
	public async Task ReportASuccessfulEventPublishAsSuccess()
	{
		// Liveness partner of the failure arm.
		var result = await HandleAsync(new Notice(), MessageResult.Success());

		result.Succeeded.ShouldBeTrue();
	}

	private static async Task<IMessageResult> HandleAsync(IDispatchMessage message, IMessageResult reply)
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddMessageBus("remote", isRemote: true, _ => new ReplyingBus(reply));
		_ = services.AddDispatch();
		HandlerCompositionIsolation.RetainHandlerContracts(services);
		await using var provider = services.BuildServiceProvider();

		var handler = new FinalDispatchHandler(
			provider.GetRequiredService<IMessageBusProvider>(),
			NullLoggerFactory.Instance.CreateLogger<FinalDispatchHandler>(),
			retryPolicy: null,
			new Dictionary<string, MessageBusOptions>());
		var context = new FakeMessageContext { MessageId = Guid.NewGuid().ToString() };
		context.GetOrCreateRoutingFeature().RoutingDecision = RoutingDecision.Success("remote", ["remote"]);

		return await handler.HandleAsync(message, context, CancellationToken.None);
	}
}
