// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

// Published TRIMMED and not ahead-of-time compiled, then run. With AutoPromoteStatelessHandlersToSingleton on,
// a Transient handler holding per-message state must still get one instance per dispatch, and a stateless one
// must still be shared (otherwise "nothing is ever promoted" would pass every safety arm).
//
// The handler types are never named in a typeof(...).GetFields call here: that would root their fields and
// hide the condition under test. Field counts are read through instance.GetType(), which roots nothing.

using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;

using Excalibur.Dispatch;

using Microsoft.Extensions.DependencyInjection;

namespace HandlerPromotionTrimProbe;

internal static class Program
{
    private static int _failures;

    public static async Task<int> Main()
    {
        // Refuse to report a result from an untrimmed run: the sentinel type is referenced by nothing, so it
        // exists only where the trimmer did not run. The name is assembled at run time so the trimmer cannot see it.
        var sentinel = Type.GetType(string.Join('.', ["HandlerPromotionTrimProbe", "Unreferenced" + "Sentinel"]));
        if (sentinel is not null || !RuntimeFeature.IsDynamicCodeSupported)
        {
            Console.WriteLine($"REFUSED: needs a trimmed, non-AOT publish (sentinelPresent={sentinel is not null}, dynamicCode={RuntimeFeature.IsDynamicCodeSupported}).");
            return 2;
        }

        foreach (var before in new[] { true, false })
        {
            await ExpectAsync<MutableFieldHandler>(before, shared: false);
            await ExpectAsync<AutoPropertyHandler>(before, shared: false);
            await ExpectAsync<ReadonlyListHandler>(before, shared: false);
            await ExpectAsync<BaseStateHandler>(before, shared: false);
            await ExpectAsync<StatelessHandler>(before, shared: true);
        }

        Console.WriteLine(_failures == 0 ? "PASS trimmed non-AOT promotion: stateful handlers isolated, stateless handler shared." : $"FAIL {_failures} arm(s).");
        return _failures == 0 ? 0 : 1;
    }

    private static async Task ExpectAsync<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] THandler>(bool registerBeforeAddDispatch, bool shared)
        where THandler : class, IActionHandler<Ping>
    {
        Seen.Reset();
        var services = new ServiceCollection();
        services.AddLogging();
        if (registerBeforeAddDispatch) { Register<THandler>(services); }
        services.AddDispatch(dispatch => dispatch.WithOptions(options =>
            options.CrossCutting.Performance.AutoPromoteStatelessHandlersToSingleton = true));
        if (!registerBeforeAddDispatch) { Register<THandler>(services); }
        await using var provider = services.BuildServiceProvider();
        var dispatcher = provider.GetRequiredService<IDispatcher>();
        for (var i = 0; i < 2; i++)
        {
            var result = await dispatcher.DispatchAsync(new Ping(i), CancellationToken.None);
            if (!result.Succeeded) { throw new InvalidOperationException(result.ErrorMessage); }
        }

        var handlers = Seen.Handlers;
        var wasShared = handlers.Count == 2 && ReferenceEquals(handlers[0], handlers[1]);
        var fields = handlers.Count == 0 ? -1 : CountInstanceFields(handlers[0]);
        var ok = handlers.Count == 2 && wasShared == shared;
        if (!ok) { _failures++; }
        Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {typeof(THandler).Name,-20} registered {(registerBeforeAddDispatch ? "before" : "after ")} AddDispatch: shared={wasShared} expected={shared} fieldsVisibleToReflection={fields}");
    }

    private static int CountInstanceFields(object handler)
    {
        var count = 0;
        for (var type = handler.GetType(); type is not null && type != typeof(object); type = type.BaseType)
        {
            count += type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly).Length;
        }

        return count;
    }

    private static void Register<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] THandler>(IServiceCollection services)
        where THandler : class, IActionHandler<Ping>
    {
        services.AddTransient<THandler>();
        services.AddTransient<IActionHandler<Ping>, THandler>();
    }
}

internal sealed record Ping(int Number) : IDispatchAction;

internal static class Seen
{
    private static readonly List<object> Captured = [];

    public static IReadOnlyList<object> Handlers { get { lock (Captured) { return Captured.ToArray(); } } }

    public static void Reset() { lock (Captured) { Captured.Clear(); } }

    public static void Record(object handler) { lock (Captured) { Captured.Add(handler); } }
}

internal sealed class MutableFieldHandler : IActionHandler<Ping>
{
    private int _last;

    public ValueTask HandleAsync(Ping action, IMessageContext context, CancellationToken cancellationToken)
    {
        _last += action.Number;
        Seen.Record(this);
        return _last >= 0 ? ValueTask.CompletedTask : throw new InvalidOperationException();
    }
}

internal sealed class AutoPropertyHandler : IActionHandler<Ping>
{
    private int Last { get; set; }

    public ValueTask HandleAsync(Ping action, IMessageContext context, CancellationToken cancellationToken)
    {
        Last += action.Number;
        Seen.Record(this);
        return Last >= 0 ? ValueTask.CompletedTask : throw new InvalidOperationException();
    }
}

internal sealed class ReadonlyListHandler : IActionHandler<Ping>
{
    private readonly List<int> _numbers = [];

    public ValueTask HandleAsync(Ping action, IMessageContext context, CancellationToken cancellationToken)
    {
        _numbers.Add(action.Number);
        Seen.Record(this);
        return _numbers.Count > 0 ? ValueTask.CompletedTask : throw new InvalidOperationException();
    }
}

internal abstract class StateBase
{
    protected int Last { get; set; }
}

internal sealed class BaseStateHandler : StateBase, IActionHandler<Ping>
{
    public ValueTask HandleAsync(Ping action, IMessageContext context, CancellationToken cancellationToken)
    {
        Last += action.Number;
        Seen.Record(this);
        return Last >= 0 ? ValueTask.CompletedTask : throw new InvalidOperationException();
    }
}

internal sealed class StatelessHandler : IActionHandler<Ping>
{
    public ValueTask HandleAsync(Ping action, IMessageContext context, CancellationToken cancellationToken)
    {
        Seen.Record(this);
        return ValueTask.CompletedTask;
    }
}

internal sealed class UnreferencedSentinel;
