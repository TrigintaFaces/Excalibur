// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Configuration;
using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.Outbox;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Tests.Configuration;

/// <summary>
/// A handler that injects <see cref="IOutboxWriter"/> and declares no message context of its own can write
/// to the outbox.
/// </summary>
/// <remarks>
/// The writer finds the current dispatch through the ambient message context. That context is published
/// for every handler, whether or not the handler declares one, so a handler does not have to inject
/// <see cref="IMessageContextAccessor"/> merely to make a collaborator beneath it work. Both handler shapes
/// are covered because they run on different terminal dispatch paths.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
public sealed class AHandlerThatWritesToTheOutboxNeedsNoContextDeclarationShould
{
	[Fact]
	public async Task WriteFromAHandlerThatReturnsNothing()
	{
		using var provider = Build();
		var dispatcher = provider.GetRequiredService<IDispatcher>();

		var result = await dispatcher
			.DispatchAsync(new PlaceOrder(), new MessageContext(), CancellationToken.None)
			.ConfigureAwait(false);

		result.Succeeded.ShouldBeTrue(result.ErrorMessage);
		provider.GetRequiredService<WriteLog>().Writes.ShouldBe(1, "the handler must have reached the writer and returned from it");
	}

	[Fact]
	public async Task WriteFromAHandlerThatReturnsAResponse()
	{
		using var provider = Build();
		var dispatcher = provider.GetRequiredService<IDispatcher>();

		var result = await dispatcher
			.DispatchAsync<PlaceOrderForId, int>(new PlaceOrderForId(), new MessageContext(), CancellationToken.None)
			.ConfigureAwait(false);

		result.Succeeded.ShouldBeTrue(result.ErrorMessage);
		result.ReturnValue.ShouldBe(7);
		provider.GetRequiredService<WriteLog>().Writes.ShouldBe(1, "the handler must have reached the writer and returned from it");
	}

	private static ServiceProvider Build()
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddDispatch(static b => b.UseOutbox());
		_ = services.AddSingleton(A.Fake<IOutboxStore>());
		_ = services.AddSingleton<WriteLog>();
		_ = services.AddActionHandler<PlaceOrder, WritingHandler>();
		_ = services.AddActionHandler<PlaceOrderForId, int, WritingHandlerWithResponse>();
		return services.BuildServiceProvider();
	}

	internal sealed class WriteLog
	{
		internal int Writes { get; set; }
	}

	internal sealed class PlaceOrder : IDispatchAction;

	internal sealed class PlaceOrderForId : IDispatchAction<int>;

	[MessageName("order-placed-follow-up")]
	internal sealed class FollowUp : IDispatchEvent;

	// Neither handler declares a message context: no settable IMessageContext property, no
	// IMessageContextAware, no IMessageContextAccessor in the constructor.
	internal sealed class WritingHandler(IOutboxWriter writer, WriteLog log) : IActionHandler<PlaceOrder>
	{
		public async ValueTask HandleAsync(PlaceOrder action, IMessageContext context, CancellationToken cancellationToken)
		{
			await writer.WriteAsync(new FollowUp(), destination: null, context, cancellationToken).ConfigureAwait(false);
			log.Writes++;
		}
	}

	internal sealed class WritingHandlerWithResponse(IOutboxWriter writer, WriteLog log) : IActionHandler<PlaceOrderForId, int>
	{
		public async ValueTask<int> HandleAsync(PlaceOrderForId action, IMessageContext context, CancellationToken cancellationToken)
		{
			await writer.WriteAsync(new FollowUp(), destination: null, context, cancellationToken).ConfigureAwait(false);
			log.Writes++;
			return 7;
		}
	}
}
