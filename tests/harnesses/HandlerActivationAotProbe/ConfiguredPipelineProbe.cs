// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Configuration;
using Excalibur.Dispatch.Messaging;
using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Tests.Harnesses.NativeActivation;

internal static class ConfiguredPipelineProbe
{
    internal static async Task VerifyAsync(Action<bool, string> check)
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var visits = new List<int>();
        var builder = new PipelineBuilder("native-configured", services);
        builder.Use(_ => new Step(1, visits));
        builder.Use(_ => new Step(2, visits));
        var pipeline = builder.Build();
        IMessageContext expectedContext = new MessageContext();
        IDispatchMessage expectedMessage = new Message();
        IMessageResult result = MessageResult.Success();
        DispatchRequestDelegate terminal = (message, context, _) =>
        {
            check(ReferenceEquals(message, expectedMessage) && ReferenceEquals(context, expectedContext),
                "Native configured pipeline preserves current invocation arguments");
            visits.Add(3);
            return ValueTask.FromResult(result);
        };

        for (var iteration = 0; iteration < 2; iteration++)
        {
            expectedContext = new MessageContext();
            expectedMessage = new Message();
            visits.Clear();
            var observed = await pipeline.ExecuteAsync(expectedMessage, expectedContext, terminal, CancellationToken.None);
            check(ReferenceEquals(observed, result) && visits.SequenceEqual([1, 2, 3]),
                "Native configured pipeline reuses ordered continuations");
        }

        visits.Clear();
        await pipeline.ExecuteAsync(expectedMessage, expectedContext, (_, _, _) =>
        {
            visits.Add(4);
            return ValueTask.FromResult(result);
        }, CancellationToken.None);
        check(visits.SequenceEqual([1, 2, 4]), "Native configured pipeline selects changed terminal");

        var failure = new InvalidOperationException("Native configured terminal fault");
        var pending = pipeline.ExecuteAsync(expectedMessage, expectedContext, (_, _, _) => throw failure, CancellationToken.None);
        check(pending.IsFaulted, "Native configured pipeline captures synchronous terminal fault");
        try
        {
            await pending;
            throw new InvalidOperationException("Native configured pipeline swallowed terminal fault");
        }
        catch (InvalidOperationException exception) when (ReferenceEquals(exception, failure))
        {
            check(true, "Native configured pipeline preserves original terminal exception");
        }
    }

    private sealed record Message : IDispatchAction;

    private sealed class Step(int number, List<int> visits) : IDispatchMiddleware
    {
        public DispatchMiddlewareStage? Stage => DispatchMiddlewareStage.PreProcessing;

        public ValueTask<IMessageResult> InvokeAsync(IDispatchMessage message, IMessageContext context,
            DispatchRequestDelegate nextDelegate, CancellationToken cancellationToken)
        {
            visits.Add(number);
            return nextDelegate(message, context, cancellationToken);
        }
    }
}
