// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Globalization;
using System.Text;

using Excalibur.Dispatch;
using Excalibur.EventSourcing;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Excalibur.Workflows.Properties;

/// <summary>
/// R3 for the workflow-driver seam: the journal's safety properties checked against GENERATED schedules of
/// starts, signals, clock advances, store faults, activity crashes and superseded episodes.
/// </summary>
/// <remarks>
/// <para>
/// <b>The properties.</b> After every step of every schedule: <b>S-J</b>, the journal is a prefix of one
/// sequential execution of the body (one opening, steps in body order, each step's records in their legal
/// order, no step finished twice, no signal consumed twice, at most one terminal record and it is last);
/// <b>S-E</b>, the times the activity at step <c>s</c> ran are at most the <c>ActivityScheduled</c> plus
/// <c>ActivityAttemptStarted</c> records journaled for <c>s</c>. And once the faults stop, every instance
/// ends, and its inbox is empty.
/// </para>
/// <para>
/// <b>The state this exists to reach.</b> A crash between an activity's schedule and its completion: the
/// effect may have happened and the journal does not say so. The generator produces it two ways, an
/// activity that dies after its effect and a store that refuses the completion append, and the suite
/// counts how often a resumed step re-ran with no failure recorded for the previous attempt, so a generator
/// that stopped reaching it fails here rather than passing vacuously.
/// </para>
/// <para>
/// <b>A failure reproduces.</b> Every case carries its seed; a failure prints the seed and the shortest
/// prefix of the schedule that still breaks the property.
/// </para>
/// <para>Sampling, not a proof: the model (<c>spec/tla/WorkflowDriver.tla</c>) is the state-space search.</para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Workflows")]
public sealed class WorkflowDriverProperties
{
    private const int Cases = 250;
    private const int RootSeed = 20261124;
    private const string WorkflowName = "generated";
    private const string ActivityName = "work";
    private const string SignalName = "go";
    private const string InstanceId = "inst";
    private const string ChildName = "generated-child";

    [Fact]
    public async Task Hold_SJ_and_SE_across_generated_crash_wake_and_signal_schedules()
    {
        var crashResumes = 0;
        for (var caseIndex = 0; caseIndex < Cases; caseIndex++)
        {
            var generated = Generate(RootSeed + caseIndex);
            var outcome = await RunAsync(generated, generated.Schedule.Count);
            if (outcome.Failure is not null)
            {
                var shortest = generated.Schedule.Count;
                for (var length = 1; length < generated.Schedule.Count; length++)
                {
                    if ((await RunAsync(generated, length)).Failure is not null)
                    {
                        shortest = length;
                        break;
                    }
                }

                Assert.Fail(
                    $"Seed {generated.Seed.ToString(CultureInfo.InvariantCulture)}: {outcome.Failure}"
                    + Environment.NewLine + "Shortest failing prefix:" + Environment.NewLine
                    + Describe(generated, shortest));
            }

            crashResumes += outcome.CrashResumes;
        }

        Assert.True(crashResumes > 0,
            "The generator must reach a step resumed after a crash between its schedule and its completion.");
    }

    // ---------------------------------------------------------------- generation

    private enum Op { Act, Timer, Signal, Child }

    private enum Kind { Resume, Advance, Signal, Wake, FaultAppend, ActivityFails, ActivityCrashes, Superseded, Suspend, Release, Query }

    private sealed record Step(Kind Kind, int Value, string? EventType = null, bool AfterCommit = false);

    private sealed record Case(int Seed, IReadOnlyList<Op> Body, IReadOnlyList<Step> Schedule);

    private static readonly string[] FaultableTypes =
    [
        nameof(ActivityScheduled), nameof(ActivityAttemptStarted), nameof(ActivityCompleted),
        nameof(ActivityAttemptFailed), nameof(TimerCreated), nameof(TimerFired), nameof(SignalAwaited),
        nameof(SignalReceived), nameof(WorkflowCompleted), nameof(ChildWorkflowScheduled), nameof(ChildWorkflowCompleted),
        nameof(WorkflowSuspended), nameof(WorkflowResumed),
    ];

    private static Case Generate(int seed)
    {
        var random = new Random(seed);
        var body = Enumerable.Range(0, random.Next(1, 5))
            .Select(_ => random.Next(5) switch { 0 => Op.Timer, 1 => Op.Signal, 2 => Op.Child, _ => Op.Act })
            .ToArray();
        var schedule = new List<Step>();
        for (var i = random.Next(6, 24); i > 0; i--)
        {
            schedule.Add(random.Next(19) switch
            {
                16 => new Step(Kind.Suspend, 0),
                17 => new Step(Kind.Release, 0),
                18 => new Step(Kind.Query, 0),
                < 4 => new Step(Kind.Resume, 0),
                < 6 => new Step(Kind.Advance, random.Next(0, 4)),
                < 8 => new Step(Kind.Signal, random.Next(3)),
                8 => new Step(Kind.Wake, 0),
                < 11 => new Step(Kind.FaultAppend, 0, FaultableTypes[random.Next(FaultableTypes.Length)], random.Next(2) == 0),
                11 => new Step(Kind.ActivityFails, 0),
                < 14 => new Step(Kind.ActivityCrashes, 0),
                _ => new Step(Kind.Superseded, 0),
            });
        }

        return new Case(seed, body, schedule);
    }

    private static string Describe(Case generated, int length)
    {
        var text = new StringBuilder("body: ").AppendJoin(", ", generated.Body).AppendLine();
        foreach (var step in generated.Schedule.Take(length))
        {
            text.Append("  ").Append(step.Kind).Append(' ').Append(step.Value.ToString(CultureInfo.InvariantCulture));
            if (step.EventType is not null)
            {
                text.Append(' ').Append(step.EventType).Append(step.AfterCommit ? " after commit" : " before commit");
            }

            text.AppendLine();
        }

        return text.ToString();
    }

    // ---------------------------------------------------------------- execution

    private sealed record Outcome(string? Failure, int CrashResumes);

    private static async Task<Outcome> RunAsync(Case generated, int length)
    {
        var world = new World();
        await using var provider = Build(world, generated.Body);
        var executor = provider.GetRequiredService<IWorkflowExecutor>();
        var control = provider.GetRequiredService<IWorkflowInstanceControl>();
        var resumer = provider.GetRequiredService<IWorkflowResumer>();
        var index = provider.GetRequiredService<IWorkflowInstanceIndex>();
        var admin = provider.GetRequiredService<IWorkflowStoreAdmin>();
        var key = new WorkflowIndexKey(KeyedTenantPartition.FromContext(provider.GetRequiredService<ITenantContext>()).TenantId, InstanceId);

        await Attempt(() => executor.StartAsync(WorkflowName, InstanceId, "in", CancellationToken.None).AsTask());
        if (Check(world, generated.Body) is { } startFailure)
        {
            return new Outcome("after start: " + startFailure, world.CrashResumes(generated.Body));
        }

        var signals = 0;
        foreach (var (step, position) in generated.Schedule.Take(length).Select((s, i) => (s, i)))
        {
            switch (step.Kind)
            {
                case Kind.Resume:
                    await Attempt(() => resumer.ResumeDueAsync(4, CancellationToken.None).AsTask());
                    break;
                case Kind.Advance:
                    world.Clock.Advance(TimeSpan.FromMinutes(step.Value));
                    break;
                case Kind.Signal:
                    await Attempt(() => executor.SignalAsync(InstanceId, SignalName, "sig-" + step.Value, "p" + signals++, CancellationToken.None).AsTask());
                    break;
                case Kind.Wake:
                    await index.WakeAsync(key, CancellationToken.None);
                    break;
                case Kind.FaultAppend:
                    world.Store.FaultNext = (step.EventType!, step.AfterCommit);
                    break;
                case Kind.ActivityFails:
                    world.Plan = Behaviour.Fail;
                    break;
                case Kind.ActivityCrashes:
                    world.Plan = Behaviour.Crash;
                    break;
                case Kind.Superseded:
                    await RunSupersededAsync(provider, index);
                    break;
                case Kind.Suspend:
                    await Attempt(() => control.SuspendAsync(InstanceId, "generated", CancellationToken.None).AsTask());
                    break;
                case Kind.Release:
                    await Attempt(() => control.ResumeAsync(InstanceId, "generated", CancellationToken.None).AsTask());
                    break;
                case Kind.Query:
                {
                    // A query journals nothing and runs nothing.
                    var journaled = world.Journal.Count;
                    var effects = world.Effects.Values.Sum();
                    await Attempt(() => control.QueryAsync<int>(InstanceId, "steps", CancellationToken.None).AsTask());
                    if (world.Journal.Count != journaled || world.Effects.Values.Sum() != effects)
                    {
                        return new Outcome($"after step {position.ToString(CultureInfo.InvariantCulture)} (Query): a query wrote or ran something", world.CrashResumes(generated.Body));
                    }

                    break;
                }
            }

            if (Check(world, generated.Body) is { } failure)
            {
                return new Outcome($"after step {position.ToString(CultureInfo.InvariantCulture)} ({step.Kind}): {failure}", world.CrashResumes(generated.Body));
            }

            // An entry the index reports Suspended is never claimable, whatever woke it. (The probe claims nothing
            // when the property holds.)
            if (await admin.GetSummaryAsync(InstanceId, CancellationToken.None) is { Status: WorkflowStatus.Suspended }
                && (await index.ClaimDueAsync("probe", 4, TimeSpan.FromMinutes(1), CancellationToken.None)).Any(c => c.Key == key))
            {
                return new Outcome($"after step {position.ToString(CultureInfo.InvariantCulture)} ({step.Kind}): a suspended entry was claimed", world.CrashResumes(generated.Body));
            }
        }

        // Liveness: once the faults stop and every awaited signal is sent, the instance ends: its journal is
        // terminal AND its entry has been released terminal (the release that empties the inbox).
        world.Store.FaultNext = null;
        world.Plan = Behaviour.Succeed;
        async Task<bool> EndedAsync() => IsTerminal(world.Journal)
            && await admin.GetSummaryAsync(InstanceId, CancellationToken.None) is { Status: not (WorkflowStatus.Running or WorkflowStatus.Suspended) };
        for (var round = 0; round < 40 && !await EndedAsync(); round++)
        {
            await Attempt(() => control.ResumeAsync(InstanceId, "drain", CancellationToken.None).AsTask());
            await Attempt(() => executor.SignalAsync(InstanceId, SignalName, "late-" + round, "late", CancellationToken.None).AsTask());
            world.Clock.Advance(TimeSpan.FromMinutes(10));
            await Attempt(() => resumer.ResumeDueAsync(4, CancellationToken.None).AsTask());
            if (Check(world, generated.Body) is { } failure)
            {
                return new Outcome($"while draining: {failure}", world.CrashResumes(generated.Body));
            }
        }

        if (!await EndedAsync())
        {
            return new Outcome("the instance never ended once the faults stopped", world.CrashResumes(generated.Body));
        }

        var left = await provider.GetRequiredService<IWorkflowSignalInbox>().DrainAsync(InstanceId, CancellationToken.None);
        return left.Count != 0
            ? new Outcome($"the inbox of an ended instance still holds {left.Count.ToString(CultureInfo.InvariantCulture)} signal(s)", 0)
            : new Outcome(null, world.CrashResumes(generated.Body));
    }

    // An episode under a claim the index has since superseded: a zombie executor that missed its lost lease.
    private static async Task RunSupersededAsync(ServiceProvider provider, IWorkflowInstanceIndex index)
    {
        var current = (await index.ClaimDueAsync("current", 1, TimeSpan.FromMinutes(1), CancellationToken.None)).SingleOrDefault();
        if (current is null)
        {
            return;
        }

        foreach (var claim in new[] { current with { Owner = "superseded", FencingToken = current.FencingToken - 1 }, current })
        {
            using var tenant = TenantContextHolder.BeginScope(claim.Key.TenantId);
            await using var scope = provider.CreateAsyncScope();
            await Attempt(() => scope.ServiceProvider.GetRequiredService<WorkflowExecutor>()
                .RunEpisodeAsync(claim, start: null, rethrowEngineErrors: false, CancellationToken.None).AsTask());
        }
    }

    // Faults are the point of the schedule; an engine condition surfacing from a call is expected.
    private static async Task Attempt(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception)
        {
        }
    }

    private static ServiceProvider Build(World world, IReadOnlyList<Op> body)
    {
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(world.Clock);
        services.AddSingleton(world);
        services.AddInMemoryEventStore();
        services.AddSingleton<IEventStore>(sp => world.Store.Wrap(sp.GetRequiredKeyedService<IEventStore>("inmemory")));
        services.AddSingleton<IEventSerializer>(new JsonEventSerializer());
        services.AddWorkflows();
        services.Configure<WorkflowOptions>(o => o.EngineErrorRetryDelay = TimeSpan.Zero);
        services.AddActivity<WorkActivity, string, string>(
            ActivityName,
            new ActivityRetryPolicy { MaxAttempts = 2, InitialInterval = TimeSpan.FromMinutes(1), BackoffCoefficient = 1 });
        services.AddWorkflow<string, string>(ChildName, (_, input, _) => ValueTask.FromResult(input));
        services.AddWorkflow<string, string>(WorkflowName, async (context, input, ct) =>
        {
            var done = 0;
            context.SetQueryHandler("steps", () => done);
            foreach (var op in body)
            {
                done++;
                switch (op)
                {
                    case Op.Child:
                        _ = await context.CallChildWorkflowAsync<string>(ChildName, input, ParentClosePolicy.Terminate, ct);
                        break;
                    case Op.Act:
                        _ = await context.CallActivityAsync<string>(ActivityName, input, ct);
                        break;
                    case Op.Timer:
                        await context.CreateTimerAsync(TimeSpan.FromMinutes(2), ct);
                        break;
                    case Op.Signal:
                        _ = await context.WaitForSignalAsync<string>(SignalName, ct);
                        break;
                }
            }

            return "done";
        });
        return services.BuildServiceProvider();
    }

    // ---------------------------------------------------------------- the properties

    private static bool IsTerminal(IReadOnlyList<WorkflowJournalEvent> journal) =>
        journal.Count > 0 && journal[^1] is WorkflowCompleted or WorkflowFailed or WorkflowTerminated or WorkflowContinuedAsNew;

    private static int? StepOf(WorkflowJournalEvent e) => e switch
    {
        ActivityScheduled x => x.StepOrdinal,
        ActivityAttemptStarted x => x.StepOrdinal,
        ActivityAttemptFailed x => x.StepOrdinal,
        ActivityCompleted x => x.StepOrdinal,
        ActivityFailed x => x.StepOrdinal,
        TimerCreated x => x.StepOrdinal,
        TimerFired x => x.StepOrdinal,
        SignalAwaited x => x.StepOrdinal,
        SignalReceived x => x.StepOrdinal,
        ChildWorkflowScheduled x => x.StepOrdinal,
        ChildWorkflowCompleted x => x.StepOrdinal,
        _ => null,
    };

    private static bool Finishes(WorkflowJournalEvent e) => e is ActivityCompleted or TimerFired or SignalReceived or ChildWorkflowCompleted;

    private static bool Belongs(WorkflowJournalEvent e, Op op) => op switch
    {
        Op.Act => e is ActivityScheduled or ActivityAttemptStarted or ActivityAttemptFailed or ActivityCompleted or ActivityFailed,
        Op.Timer => e is TimerCreated or TimerFired,
        Op.Child => e is ChildWorkflowScheduled or ChildWorkflowCompleted,
        _ => e is SignalAwaited or SignalReceived,
    };

    private static string? Check(World world, IReadOnlyList<Op> body)
    {
        var j = world.Journal;
        if (j.Count == 0)
        {
            return null;
        }

        // S-J
        if (j[0] is not WorkflowStarted)
        {
            return "the journal does not open with WorkflowStarted";
        }

        var lastStep = -1;
        var finished = new HashSet<int>();
        var once = new HashSet<(int, Type)>();
        var consumed = new HashSet<string>(StringComparer.Ordinal);
        var suspended = false;
        for (var i = 0; i < j.Count; i++)
        {
            var e = j[i];
            if (e is WorkflowSuspended)
            {
                if (suspended)
                {
                    return "a second suspension with no resumption between";
                }

                suspended = true;
            }
            else if (e is WorkflowResumed)
            {
                if (!suspended)
                {
                    return "a resumption that follows no suspension";
                }

                suspended = false;
            }
            else if (suspended && e is not WorkflowTerminated)
            {
                return $"{e.GetType().Name} at {i.ToString(CultureInfo.InvariantCulture)} was appended while the instance was suspended";
            }

            if (i > 0 && e is WorkflowStarted)
            {
                return $"a second WorkflowStarted at {i.ToString(CultureInfo.InvariantCulture)}";
            }

            if (IsTerminal([e]) && i != j.Count - 1)
            {
                return $"{e.GetType().Name} at {i.ToString(CultureInfo.InvariantCulture)} is not last";
            }

            if (e is WorkflowCompleted && Enumerable.Range(0, body.Count).Any(s => !finished.Contains(s)))
            {
                return "WorkflowCompleted with an unfinished step";
            }

            if (e is WorkflowFailed && !j.Take(i).Any(x => x is ActivityFailed))
            {
                return "WorkflowFailed with no terminal activity failure before it";
            }

            if (StepOf(e) is not { } s)
            {
                continue;
            }

            if (s >= body.Count || !Belongs(e, body[s]))
            {
                return $"{e.GetType().Name} at step {s.ToString(CultureInfo.InvariantCulture)} does not belong to the body";
            }

            if (s < lastStep)
            {
                return $"step {s.ToString(CultureInfo.InvariantCulture)} after step {lastStep.ToString(CultureInfo.InvariantCulture)}";
            }

            if (s > 0 && !finished.Contains(s - 1))
            {
                return $"step {s.ToString(CultureInfo.InvariantCulture)} began before step {(s - 1).ToString(CultureInfo.InvariantCulture)} finished";
            }

            if (finished.Contains(s) || j.Take(i).Any(x => x is ActivityFailed f && f.StepOrdinal == s))
            {
                return $"{e.GetType().Name} at step {s.ToString(CultureInfo.InvariantCulture)} after the step ended";
            }

            if (e is not (ActivityAttemptStarted or ActivityAttemptFailed) && !once.Add((s, e.GetType())))
            {
                return $"two {e.GetType().Name} at step {s.ToString(CultureInfo.InvariantCulture)}";
            }

            if (e is ActivityAttemptStarted or ActivityAttemptFailed or ActivityCompleted or ActivityFailed
                && !once.Contains((s, typeof(ActivityScheduled))))
            {
                return $"{e.GetType().Name} at step {s.ToString(CultureInfo.InvariantCulture)} before ActivityScheduled";
            }

            if ((e is ChildWorkflowCompleted && !once.Contains((s, typeof(ChildWorkflowScheduled))))
                || (e is TimerFired && !once.Contains((s, typeof(TimerCreated))))
                || (e is SignalReceived && !once.Contains((s, typeof(SignalAwaited)))))
            {
                return $"{e.GetType().Name} at step {s.ToString(CultureInfo.InvariantCulture)} before its wait was journaled";
            }

            if (e is SignalReceived received && !consumed.Add(received.SignalId))
            {
                return $"signal {received.SignalId} consumed twice";
            }

            if (Finishes(e))
            {
                finished.Add(s);
            }

            lastStep = s;
        }

        // S-E
        foreach (var (step, runs) in world.Effects)
        {
            var claims = j.Count(e => e is ActivityScheduled a && a.StepOrdinal == step)
                + j.Count(e => e is ActivityAttemptStarted a && a.StepOrdinal == step);
            if (runs > claims)
            {
                return $"the activity at step {step.ToString(CultureInfo.InvariantCulture)} ran {runs.ToString(CultureInfo.InvariantCulture)} time(s) against {claims.ToString(CultureInfo.InvariantCulture)} journaled attempt(s)";
            }
        }

        return null;
    }

    // ---------------------------------------------------------------- the world

    private enum Behaviour { Succeed, Fail, Crash }

    private sealed class World
    {
        public FakeTimeProvider Clock { get; } = new(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));

        public FaultingStore Store { get; } = new();

        public Dictionary<int, int> Effects { get; } = [];

        public Behaviour Plan { get; set; }

        public IReadOnlyList<WorkflowJournalEvent> Journal => Store.Journal;

        // Resumed attempts of a step whose previous attempt left no failure record: the crash between
        // schedule and completion, re-entered.
        public int CrashResumes(IReadOnlyList<Op> body)
        {
            var count = 0;
            WorkflowJournalEvent? previous = null;
            foreach (var e in Journal)
            {
                if (e is ActivityAttemptStarted && previous is ActivityScheduled or ActivityAttemptStarted)
                {
                    count++;
                }

                if (StepOf(e) is not null)
                {
                    previous = e;
                }
            }

            return count;
        }
    }

    private sealed class WorkActivity(World world) : IActivity<string, string>
    {
        public ValueTask<string> ExecuteAsync(string input, WorkflowActivityContext context, CancellationToken cancellationToken)
        {
            world.Effects[context.StepOrdinal] = world.Effects.GetValueOrDefault(context.StepOrdinal) + 1;
            var plan = world.Plan;
            world.Plan = Behaviour.Succeed;
            return plan switch
            {
                Behaviour.Fail => throw new InvalidOperationException("a business failure"),
                // The effect happened; the process died before anything recorded it.
                Behaviour.Crash => throw new OperationCanceledException("the process died after the effect"),
                _ => ValueTask.FromResult(input),
            };
        }
    }

    // Records every committed append in order (the journal the properties read), and fails the next append
    // of a chosen record type either before it commits or after.
    private sealed class FaultingStore
    {
        private readonly List<WorkflowJournalEvent> _journal = [];

        // The store receives serialized journal entries; decode each by its declared name for the model.
        private static readonly Dictionary<string, Type> JournalTypes = typeof(WorkflowJournalEvent).Assembly.GetTypes()
            .Where(static t => !t.IsAbstract && typeof(WorkflowJournalEvent).IsAssignableFrom(t))
            .ToDictionary(static t => MessageNameHelper.GetName(t), StringComparer.Ordinal);

        private static WorkflowJournalEvent Decode(EventData e) =>
            (WorkflowJournalEvent)System.Text.Json.JsonSerializer.Deserialize(
                e.Data.Span, JournalTypes[e.EventType], EventSerializationDefaults.Canonical)!;

        public (string Type, bool AfterCommit)? FaultNext { get; set; }

        public IReadOnlyList<WorkflowJournalEvent> Journal => _journal;

        public IEventStore Wrap(IEventStore inner) => new Store(this, inner);

        private sealed class Store(FaultingStore owner, IEventStore inner) : IEventStore, IEventStoreStreamReader
        {
            public object? GetService(Type serviceType) =>
                serviceType == typeof(IEventStoreStreamReader) ? this : null;

            public ValueTask<IReadOnlyList<StoredEvent>> LoadAsync(string id, string type, CancellationToken ct) =>
                inner.LoadAsync(id, type, ct);

            public ValueTask<IReadOnlyList<StoredEvent>> LoadAsync(string id, string type, long version, CancellationToken ct) =>
                inner.LoadAsync(id, type, version, ct);

            public async ValueTask<AppendResult> AppendAsync(
                string id, string type, IEnumerable<EventData> events, long version, CancellationToken ct)
            {
                var list = events.ToList();
                var fault = owner.FaultNext is { } f && list.Any(e => e.EventType == "Excalibur.Workflows." + f.Type) ? owner.FaultNext : null;
                if (fault is { AfterCommit: false })
                {
                    owner.FaultNext = null;
                    throw new IOException("store fault before commit");
                }

                var result = await inner.AppendAsync(id, type, list, version, ct);
                if (result.Success && string.Equals(id, InstanceId, StringComparison.Ordinal))
                {
                    owner._journal.AddRange(list.Select(Decode));
                }

                if (fault is { AfterCommit: true })
                {
                    owner.FaultNext = null;
                    throw new IOException("store fault after commit");
                }

                return result;
            }

            public ValueTask<long> GetHeadAsync(KeyedTenantPartition tenant, string id, string type, CancellationToken ct) =>
                Reader.GetHeadAsync(tenant, id, type, ct);

            public ValueTask<IReadOnlyList<StoredEvent>> LoadPageAsync(
                KeyedTenantPartition tenant, string id, string type, long afterVersion, int maxCount, CancellationToken ct) =>
                Reader.LoadPageAsync(tenant, id, type, afterVersion, maxCount, ct);

            private IEventStoreStreamReader Reader =>
                (IEventStoreStreamReader)inner.GetService(typeof(IEventStoreStreamReader))!;
        }
    }
}
