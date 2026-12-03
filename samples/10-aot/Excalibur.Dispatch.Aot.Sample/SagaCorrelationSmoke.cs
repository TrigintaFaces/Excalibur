// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

using System.Runtime.CompilerServices;
using System.Text.Json;

using Excalibur.Saga.DependencyInjection;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Aot.Sample;

internal static class SagaCorrelationSmoke
{
    internal static void Run()
    {
        Check(!RuntimeFeature.IsDynamicCodeSupported && !RuntimeFeature.IsDynamicCodeCompiled, "Actual native executable required.");
        Check(!JsonSerializer.IsReflectionEnabledByDefault, "Reflection JSON must remain disabled.");
        Check(SagaCorrelation.ToSagaId("OrderSaga", "ORDER-1001") == Guid.Parse("d78942e7-1813-8939-b17c-230d208af7b3"), "Framed derivation/network byte order drifted.");
        Check(SagaCorrelation.ToSagaId("a\u001fb", "c") != SagaCorrelation.ToSagaId("a", "b\u001fc"), "Literal delimiter aliases remain.");
        Check(SagaCorrelation.ToSagaId("\u03C0\U0001F69A", "\u00E9\0x") == Guid.Parse("ee33ec56-70f5-8556-9664-98e693ff5339"), "Literal Unicode/NUL UTF8 frame drifted.");
        var typed = SagaCorrelation.ToSagaId<GenericSaga<Dictionary<string, int[]>>>("ORDER-1001");
        Check(typed == Guid.Parse("8c84d839-469d-829d-b89a-ce8260ebe3e3"), "Version-free generic type scope drifted under NativeAOT.");
        Check(typed == SagaCorrelation.ToSagaId<GenericSaga<Dictionary<string, int[]>>>("ORDER-1001"), "Typed repeat drifted.");
        Check(SagaCorrelation.ToSagaId<GenericSaga<int[]>>("key") != SagaCorrelation.ToSagaId<GenericSaga<int[,]>>("key"), "Array shape lost from typed identity.");
        VerifyKeyedFirstComposition();
        Console.WriteLine("PASS actual NativeAOT saga correlation: framed literal Unicode keys, typed generic/array scope, UUIDv8 golden values and keyed-first CorrelateBy composition; reflection JSON disabled.");
    }

    private static void VerifyKeyedFirstComposition()
    {
        var services = new ServiceCollection();
        var isolated = new IsolatedRegistry();
        services.AddKeyedSingleton<ISagaCorrelationRegistry>("isolated", isolated);
        // Exercise the public correlation extension without claiming that the annotated
        // AddSagas hosting/persistence composition is NativeAOT compatible.
        var builder = new CorrelationBuilder(services);
        builder.CorrelateBy<GenericSaga<int>, Submitted>(static message => message.OrderId);
        builder.CorrelateBy<GenericSaga<int>, Shipped>(static message => message.OrderId);
        using var provider = services.BuildServiceProvider();
        var registry = provider.GetRequiredService<ISagaCorrelationRegistry>();
        Check(!ReferenceEquals(registry, isolated), "Keyed registry became the unkeyed registry.");
        Check(registry.TryResolveSagaId(typeof(GenericSaga<int>), new Submitted("ORDER-7"), out var submitted), "First declaration was lost.");
        Check(registry.TryResolveSagaId(typeof(GenericSaga<int>), new Shipped("ORDER-7"), out var shipped), "Second declaration was lost.");
        Check(submitted == SagaCorrelation.ToSagaId<GenericSaga<int>>("ORDER-7") && shipped == submitted, "Declarations did not share the expected correlation.");
        Check(registry.TryResolveSagaId(typeof(GenericSaga<int>), new Submitted("ORDER-8"), out var other)
            && other == SagaCorrelation.ToSagaId<GenericSaga<int>>("ORDER-8") && other != submitted, "Business keys were ignored.");
        Check(ReferenceEquals(provider.GetRequiredKeyedService<ISagaCorrelationRegistry>("isolated"), isolated), "Keyed registration was replaced.");
        Check(isolated.Calls == 0, "Unkeyed resolution consulted the keyed registry.");
        Check(!isolated.TryResolveSagaId(typeof(GenericSaga<int>), new Submitted("ORDER-7"), out _), "Keyed registry acquired an unkeyed declaration.");
    }

    private sealed record Submitted(string OrderId);
    private sealed record Shipped(string OrderId);
    private sealed class CorrelationBuilder(IServiceCollection services) : ISagaBuilder
    {
        public IServiceCollection Services { get; } = services;
    }
    private sealed class IsolatedRegistry : ISagaCorrelationRegistry
    {
        public int Calls { get; private set; }
        public bool TryResolveSagaId(Type sagaType, object message, out Guid sagaId)
        {
            Calls++;
            sagaId = Guid.Empty;
            return false;
        }
    }
    private static void Check(bool condition, string message)
    { if (!condition) { throw new InvalidOperationException(message); } }
    private sealed class GenericSaga<T> { }
}
