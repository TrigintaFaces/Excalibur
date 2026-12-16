// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Delivery.Handlers;
using Excalibur.Dispatch.Messaging;

namespace Excalibur.Dispatch.Tests.Messaging.Delivery.Handlers;

/// <summary>The former split warmup/frozen state is replaced by one stable cell publication address.</summary>
[Collection("HandlerInvokerRegistry")]
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
[Trait("Pattern", "Regression")]
public sealed class HandlerInvokerWarmupRaceShould
{
    [Fact]
    public async Task KeepCapturedInvocationValidAcrossFreezeAndReplacement()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        HandlerInvokerRegistry.RegisterInvoker<RaceHandler, RaceMessage, string>(
            (Func<RaceHandler, RaceMessage, IMessageContext, CancellationToken, Task<string>>)(async (_, _, _, _) =>
            {
                entered.SetResult();
                await release.Task;
                return "old";
            }));
        var cell = HandlerInvokerRegistry.GetRequiredCell(new InvocationKey(typeof(RaceHandler), typeof(RaceMessage)));
        var pending = new HandlerInvoker().InvokeAsync(new RaceHandler(), new RaceMessage(), new MessageContext(), CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        HandlerInvoker.FreezeCache();
        HandlerInvokerRegistry.RegisterInvoker<RaceHandler, RaceMessage, string>(static (_, _, _, _) => Task.FromResult("new"));
        HandlerInvokerRegistry.GetRequiredCell(new InvocationKey(typeof(RaceHandler), typeof(RaceMessage))).ShouldBeSameAs(cell);
        try
        {
            (await new HandlerInvokerAot().InvokeAsync(new RaceHandler(), new RaceMessage(), new MessageContext(), CancellationToken.None)).ShouldBe("new");
        }
        finally
        {
            release.TrySetResult();
        }

        (await pending).ShouldBe("old");
    }

    private sealed class RaceMessage : IDispatchMessage;
    private sealed class RaceHandler;
}
