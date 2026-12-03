// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Middleware.Outbox;
using Excalibur.Dispatch.Options.Middleware;
using Excalibur.Dispatch.Outbox;
using Excalibur.Dispatch.Serialization;

using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Dispatch.Tests.Messaging.Outbox;

/// <summary>
/// The staging middleware wakes the in-process drain through the signal the real <c>AddDispatch</c>
/// registration provides, once per staging batch, and only when it actually staged something.
/// </summary>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait("Component", "Dispatch.Core")]
public sealed class OutboxStagingWakesTheDrainShould
{
	[Fact]
	public async Task SignalTheDrain_AfterStagingAMessage()
	{
		var services = new ServiceCollection();
		_ = services.AddDispatch();
		await using var provider = services.BuildServiceProvider();
		var signal = provider.GetRequiredService<OutboxDispatchSignal>();

		await CreateMiddleware().InvokeAsync(A.Fake<IDispatchMessage>(), CreateContext(provider), Stage(one: true), CancellationToken.None);

		(await signal.WaitAsync(TimeSpan.Zero, CancellationToken.None)).ShouldBeTrue("a staged message must wake the drain");
	}

	[Fact]
	public async Task NotSignal_WhenNothingWasStaged()
	{
		var services = new ServiceCollection();
		_ = services.AddDispatch();
		await using var provider = services.BuildServiceProvider();
		var signal = provider.GetRequiredService<OutboxDispatchSignal>();

		await CreateMiddleware().InvokeAsync(A.Fake<IDispatchMessage>(), CreateContext(provider), Stage(one: false), CancellationToken.None);

		(await signal.WaitAsync(TimeSpan.Zero, CancellationToken.None)).ShouldBeFalse();
	}

	private static OutboxStagingMiddleware CreateMiddleware() =>
		new(Microsoft.Extensions.Options.Options.Create(new OutboxStagingOptions { Enabled = true }),
			A.Fake<IOutboxStore>(),
			new DispatchJsonSerializer(),
			NullLogger<OutboxStagingMiddleware>.Instance);

	private static IMessageContext CreateContext(IServiceProvider services)
	{
		var context = A.Fake<IMessageContext>();
		A.CallTo(() => context.Items).Returns(new Dictionary<string, object>(StringComparer.Ordinal));
		A.CallTo(() => context.Features).Returns(new Dictionary<Type, object>());
		A.CallTo(() => context.RequestServices).Returns(services);
		return context;
	}

	private static DispatchRequestDelegate Stage(bool one) => (_, ctx, _) =>
	{
		if (one)
		{
			ctx.GetItem<OutboxContext>("OutboxContext")!.AddOutboundMessage(new StagedMessage(), "downstream");
		}

		return new ValueTask<IMessageResult>(MessageResult.Success());
	};

	private sealed class StagedMessage : IDispatchMessage;
}
