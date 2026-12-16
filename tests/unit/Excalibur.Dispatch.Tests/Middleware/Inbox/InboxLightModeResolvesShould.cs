// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Messaging;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Tests.Middleware.Inbox;

/// <summary>
/// <c>UseInbox()</c> with no inbox store registered builds a pipeline in light mode (the in-memory
/// deduplicator), rather than failing to construct the inbox middleware on the first dispatch.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
public sealed class InboxLightModeResolvesShould
{
	public InboxLightModeResolvesShould()
	{
		Excalibur.Dispatch.Delivery.Handlers.PrecompiledDirectDispatchRegistry.RegisterActionHandler<Charge, ChargeHandler>();
	}

	[Fact]
	public async Task Build_the_pipeline_in_light_mode_and_suppress_a_redelivery_once_handled()
	{
		var calls = new List<string>();
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddSingleton(calls);
		_ = services.AddScoped<IActionHandler<Charge>, ChargeHandler>();
		_ = services.AddDispatch(d => d.UseInbox());
		await using var provider = services.BuildServiceProvider();
		var dispatcher = provider.GetRequiredService<IDispatcher>();

		var first = await dispatcher.DispatchAsync(new Charge("c-1"), Context(provider, "msg-1"), CancellationToken.None);
		var redelivery = await dispatcher.DispatchAsync(new Charge("c-1"), Context(provider, "msg-1"), CancellationToken.None);

		first.Succeeded.ShouldBeTrue(first.ErrorMessage);
		calls.ShouldBe(["c-1"], "the redelivery of a handled message is suppressed by the light-mode inbox");
		redelivery.Disposition.ShouldBe(MessageDisposition.SuppressedAsDuplicate);
	}

	/// <summary>LIVENESS of the choice: with a store registered, the container still builds full mode on it.</summary>
	[Fact]
	public async Task Use_the_registered_inbox_store_when_there_is_one()
	{
		var calls = new List<string>();
		var store = A.Fake<IInboxStore>();
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddSingleton(calls);
		_ = services.AddSingleton(store);
		_ = services.AddScoped<IActionHandler<Charge>, ChargeHandler>();
		_ = services.AddDispatch(d => d.UseInbox());
		await using var provider = services.BuildServiceProvider();
		var dispatcher = provider.GetRequiredService<IDispatcher>();

		// A bare fake store supports no admission protocol, so full mode refuses it by name. That refusal is
		// reachable only on the full-mode path, which is what this arm establishes.
		var error = await Should.ThrowAsync<InvalidOperationException>(() =>
			dispatcher.DispatchAsync(new Charge("c-2"), Context(provider, "msg-2"), CancellationToken.None).AsTask());

		error.Message.ShouldContain("registered inbox store");
		calls.ShouldBeEmpty();
	}

	private static MessageContext Context(IServiceProvider provider, string messageId) =>
		new(new Charge("c-1"), provider) { MessageId = messageId };

	internal sealed record Charge(string Id) : IDispatchAction;

	internal sealed class ChargeHandler(List<string> calls) : IActionHandler<Charge>
	{
		public ValueTask HandleAsync(Charge action, IMessageContext context, CancellationToken cancellationToken)
		{
			calls.Add(action.Id);
			return ValueTask.CompletedTask;
		}
	}
}
