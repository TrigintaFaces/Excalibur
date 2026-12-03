using System.Diagnostics.CodeAnalysis;
using System.Diagnostics.Metrics;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery.Handlers;
using Excalibur.Dispatch.Messaging;
using Excalibur.Domain.Model;
using Excalibur.EventSourcing;
using Excalibur.EventSourcing.InMemory;
using Excalibur.EventSourcing.Migration;
using Excalibur.EventSourcing.Projections;
using Excalibur.EventSourcing.Queries;
using Excalibur.EventSourcing.Subscriptions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace InlineProjectionAotProbe;

internal static class Probe
{
    // The projection interfaces conservatively annotate all providers. This probe uses only the
    // explicitly typed store below and generated event metadata; it does not certify external providers.
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Known typed probe store and generated event serializer; no reflection serialization.")]
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Known typed probe store and generated event serializer; no reflection serialization.")]
    public static async Task Main(string[] args)
    {
        if (RuntimeFeature.IsDynamicCodeSupported) { throw new InvalidOperationException("dynamic code must be disabled; a native result requires running the published native executable"); }
        if (args.Contains("--missing-event-types", StringComparer.Ordinal))
        {
            var missing = Host.CreateApplicationBuilder();
            missing.Services.AddAotEventSerializer(ProbeJson.Default);
            missing.Services.AddExcalibur(x => x.AddEventSourcing(es => es.UseInMemory()));
            using var missingHost = missing.Build();
            try { await missingHost.StartAsync(); }
            catch (InvalidOperationException error) when (error.Message.Contains("AddEventTypes", StringComparison.Ordinal))
            {
                Console.WriteLine("PASS native startup rejects an empty built-in AOT event registry with registration guidance.");
                return;
            }
            throw new InvalidOperationException("Expected missing-event-type startup rejection.");
        }
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration["NativeSnapshots:EventCountThreshold"] = "1000";
        builder.Configuration["NativeSnapshots:VersionThreshold"] = "999";
        builder.Configuration["NativeCounterSnapshot:VersionThreshold"] = "1001";
        builder.Configuration["NativeMigrations:DryRun"] = "true";
        builder.Configuration["NativeMigrations:ContinueOnError"] = "true";
        builder.Configuration["NativeMigrations:ParallelStreams"] = "2";
        builder.Configuration["NativeMigrations:BatchSize"] = "25";
        builder.Services.AddEventSourcingMigration(builder.Configuration.GetSection("NativeMigrations"));
        var store = new ProbeStore();
        var snapshots = new ProbeSnapshotManager();
        builder.Services.AddSingleton<ISnapshotManager>(snapshots);
        builder.Services.AddSingleton<IProjectionStore<ReadModel>>(store);
        builder.Services.AllowInMemoryProjectionCheckpoints();
        builder.Services.Configure<GlobalStreamProjectionOptions>(o => o.SubscriptionScope = "native-inline-probe");
        builder.Services.AddAotEventSerializer(ProbeJson.Default);
        builder.Services.AddExcalibur(x => x.AddEventSourcing(es =>
        {
            es.UseInMemory();
            es.UseAutoSnapshots<Counter>(builder.Configuration.GetSection("NativeCounterSnapshot"));
            es.UseAutoSnapshots(builder.Configuration.GetSection("NativeSnapshots"));
            es.UseAutoSnapshots(options => options.CustomPolicy = _ => snapshots.Enabled);
            es.RegisterEventTypes<Added>();
            es.AddRepository<Counter, Guid>(id => new Counter(id));
            es.AddProjection<ReadModel>(p => p.Inline().When<Added>((state, e) => state.Count += e.Amount));
        }));
        using var host = builder.Build();
        var snapshotOptions = host.Services.GetRequiredService<IOptionsMonitor<AutoSnapshotOptions>>();
        if (snapshotOptions.Get(nameof(Counter)).VersionThreshold != 1001
            || snapshotOptions.Get(nameof(Counter)).EventCountThreshold != 1000
            || snapshotOptions.Get("OtherAggregate").VersionThreshold != 999)
        { throw new InvalidOperationException("Native generated snapshot configuration composition failed."); }
        var migrationOptions = host.Services.GetRequiredService<IOptions<MigrationRunnerOptions>>().Value;
        if (!migrationOptions.DryRun || !migrationOptions.ContinueOnError
            || migrationOptions.ParallelStreams != 2 || migrationOptions.BatchSize != 25)
        { throw new InvalidOperationException("Native generated migration scalar configuration failed."); }
        Console.WriteLine("PASS native generated snapshot and migration options binding; this does not certify migration execution.");
        // Foreground save works without starting a worker or even starting the Host.
        var repository = host.Services.GetRequiredService<IEventSourcedRepository<Counter, Guid>>();
        var aggregate = new Counter(Guid.NewGuid());
        for (var i = 0; i < 20; i++) { aggregate.Add(); }
        var save = await repository.SaveAsync(aggregate, CancellationToken.None);
        if (save.Projections != ProjectionFreshness.Attested || save.SessionToken is not > 0 || store.Count != 20 || store.Writes != 1) { throw new InvalidOperationException("Native foreground fold failed."); }
        store.Fail = true;
        aggregate.Add();
        var pending = await repository.SaveAsync(aggregate, CancellationToken.None);
        if (pending.Projections != ProjectionFreshness.BoundExpired)
        { throw new InvalidOperationException("Expected a committed save whose read model is behind."); }
        if (pending.CommittedVersion != 21 || pending.SessionToken is null)
        { throw new InvalidOperationException("Lost commit evidence."); }
        store.Fail = false;
        // Automatic startup recovery, without issuing another save or explicitly driving a processor.
        await host.StartAsync();
        var reader = host.Services.GetRequiredService<IProjectionSessionReader>();
        var read = await reader.ReadAsync<ReadModel>(aggregate.Id.ToString(), pending, CancellationToken.None);
        if (read.Freshness != ProjectionFreshness.Fresh || read.Projection?.Count != 21 || store.Writes != 2)
        { throw new InvalidOperationException("Native recovery failed."); }
        var reloaded = await repository.GetByIdAsync(aggregate.Id, CancellationToken.None);
        if (reloaded is null || ReferenceEquals(reloaded, aggregate) || reloaded.Total != 21 || reloaded.Version != 21)
        { throw new InvalidOperationException("Native persisted-name/payload replay failed."); }
        await host.StopAsync();
        snapshots.Enabled = true;
        using (var listener = new MeterListener())
        {
            var evaluated = 0;
            var created = 0;
            var failed = 0;
            listener.InstrumentPublished = (instrument, target) =>
            {
                if (instrument.Meter.Name == "Excalibur.EventSourcing.AutoSnapshot")
                { target.EnableMeasurementEvents(instrument); }
            };
            listener.SetMeasurementEventCallback<long>((instrument, _, _, _) =>
            {
                switch (instrument.Name)
                {
                    case "excalibur.eventsourcing.auto_snapshot.evaluated":
                        evaluated++;
                        throw new InvalidOperationException("Native evaluated listener fault.");
                    case "excalibur.eventsourcing.auto_snapshot.created":
                        created++;
                        throw new InvalidOperationException("Native created listener fault.");
                    case "excalibur.eventsourcing.auto_snapshot.failed":
                        failed++;
                        break;
                }
            });
            listener.Start();
            aggregate.Add();
            var snapshotSave = await repository.SaveAsync(aggregate, CancellationToken.None);
            if (snapshotSave.CommittedVersion != 22 || snapshotSave.SessionToken is null
                || snapshotSave.SessionToken <= pending.SessionToken || aggregate.GetUncommittedEvents().Any()
                || evaluated != 1 || created != 1 || failed != 0 || snapshots.Creates != 1 || snapshots.Saves != 1
                || snapshots.Created?.AggregateId != aggregate.Id.ToString() || snapshots.Created.Version != 22)
            { throw new InvalidOperationException($"Native snapshot listener isolation failed: version={snapshotSave.CommittedVersion}, token={snapshotSave.SessionToken}, previous={pending.SessionToken}, pendingEvents={aggregate.GetUncommittedEvents().Count}, evaluated={evaluated}, created={created}, failed={failed}, creates={snapshots.Creates}, saves={snapshots.Saves}, snapshotId={snapshots.Created?.AggregateId}, snapshotVersion={snapshots.Created?.Version}."); }
        }
        Console.WriteLine("PASS native repository snapshot orchestration survives evaluated/created listener faults with a typed test snapshot manager; snapshot readback is not covered.");
        var eventStore = host.Services.GetRequiredService<IEventStore>();
        var encoder = host.Services.GetRequiredService<EventDataEncoder>();
        var batch = encoder.Encode([new Added(2), new Added(3)], "batch-probe", "Counter");
        var first = await eventStore.AppendAsync("batch-probe", "Counter", batch, -1, CancellationToken.None);
        await eventStore.AppendAsync("batch-probe", "Counter", encoder.Encode([new Added(4)], "batch-probe", "Counter"), 1, CancellationToken.None);
        var retry = await eventStore.AppendAsync("batch-probe", "Counter", batch, 2, CancellationToken.None);
        if (retry.Outcome != AppendOutcome.AlreadyCommitted || retry.NextExpectedVersion != first.NextExpectedVersion)
        { throw new InvalidOperationException("Native ordered batch reconciliation failed."); }
        var rejected = false;
        try { await eventStore.AppendAsync("batch-probe", "Counter", [encoder.Encode(new Added(5), "batch-probe", "Counter"), batch[1]], 2, CancellationToken.None); }
        catch (ArgumentException error) when (error.ParamName == "events") { rejected = true; }
        var batchRows = await eventStore.LoadAsync("batch-probe", "Counter", CancellationToken.None);
        if (!rejected || batchRows.Count != 3 || batchRows[0].EventId != batch[0].EventId || batchRows[1].EventId != batch[1].EventId)
        { throw new InvalidOperationException("Native partial batch rejection failed."); }
        Console.WriteLine("PASS native InMemory ordered batch retry after intervening write and partial-overlap rejection.");
        var query = host.Services.GetRequiredService<IGlobalStreamQuery>();
        var firstPage = await query.ReadAllAsync(GlobalStreamPosition.Start, 3, CancellationToken.None);
        var nextPage = await query.ReadAllAsync(new GlobalStreamPosition(3, DateTimeOffset.MinValue), 3, CancellationToken.None);
        if (!firstPage.Select(e => e.GlobalPosition).SequenceEqual(new long[] { 1, 2, 3 })
            || !nextPage.Select(e => e.GlobalPosition).SequenceEqual(new long[] { 4, 5, 6 }))
        { throw new InvalidOperationException("Native bounded global page selection lost order or exclusive cursor semantics."); }
        Console.WriteLine("PASS native bounded global query returns earliest pages across streams with exclusive cursors.");
        Console.WriteLine("PASS native Inline: 20-event single write, committed-but-behind result, automatic recovery, session read and persisted-name/payload replay; no notification handlers.");
        await VerifyAggregateResultsAsync();
    }

    private static async Task VerifyAggregateResultsAsync()
    {
        foreach (var decisionCount in new[] { 1, 3 })
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddAotEventSerializer(ProbeJson.Default);
            services.AddExcalibur(x => x.AddEventSourcing(es =>
            {
                es.UseInMemory();
                es.RegisterEventTypes<Added>();
                es.AddRepository<Counter, Guid>(id => new Counter(id));
            }));
            services.AddAggregateHandlerWithResult<Counter, Guid, IncrementCounter>(m => m.Id, (counter, message, _) =>
            {
                if (message.Change) { for (var i = 0; i < decisionCount; i++) { counter.Add(); } }
                return Task.CompletedTask;
            });
            services.AddSingleton<IHandlerInvoker, HandlerInvokerAot>();
            services.AddDispatch(_ => { });
            await using var provider = services.BuildServiceProvider();
            var repository = provider.GetRequiredService<IEventSourcedRepository<Counter, Guid>>();
            var counter = new Counter(Guid.NewGuid());
            counter.Add();
            await repository.SaveAsync(counter, CancellationToken.None);
            var dispatcher = provider.GetRequiredService<IDispatcher>();
            var result = await dispatcher.DispatchAsync<IncrementCounter, SaveResult>(
                new IncrementCounter(counter.Id, true), new MessageContext(), CancellationToken.None);
            var unchanged = await dispatcher.DispatchAsync<IncrementCounter, SaveResult>(
                new IncrementCounter(counter.Id, false), new MessageContext(), CancellationToken.None);
            var loaded = await repository.GetByIdAsync(counter.Id, CancellationToken.None);
            if (!result.Succeeded || result.ReturnValue.CommittedVersion != 1 + decisionCount
                || result.ReturnValue.SessionToken != 1 + decisionCount || loaded?.Total != 1 + decisionCount
                || !unchanged.Succeeded || unchanged.ReturnValue.SessionToken is not null
                || unchanged.ReturnValue.CommittedVersion != result.ReturnValue.CommittedVersion)
            { throw new InvalidOperationException("Native aggregate dispatch lost commit evidence or provider-specific decisions."); }
        }
        Console.WriteLine("PASS native public aggregate dispatch retains SaveResult and no-write semantics across independently configured providers.");
    }
}

[MessageName("InlineProbe.IncrementCounter")]
public sealed record IncrementCounter(Guid Id, bool Change) : IDispatchAction<SaveResult>;

internal sealed class ProbeSnapshotManager : ISnapshotManager
{
    public bool Enabled { get; set; }
    public int Creates { get; private set; }
    public int Saves { get; private set; }
    public ISnapshot? Created { get; private set; }

    public Task<ISnapshot> CreateSnapshotAsync<TAggregate>(TAggregate aggregate, CancellationToken token)
        where TAggregate : IAggregateRoot, IAggregateSnapshotSupport
    {
        token.ThrowIfCancellationRequested();
        Creates++;
        Created = Snapshot.Create(aggregate.Id, aggregate.Version, [1], aggregate.AggregateType);
        return Task.FromResult(Created);
    }

    public Task SaveSnapshotAsync(string streamId, ISnapshot snapshot, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!ReferenceEquals(snapshot, Created) || streamId != snapshot.AggregateId)
        { throw new InvalidOperationException("Snapshot persistence did not receive the created snapshot."); }
        Saves++;
        return Task.CompletedTask;
    }

    public Task<ISnapshot?> GetLatestSnapshotAsync(string streamId, string aggregateType, CancellationToken token) => Task.FromResult<ISnapshot?>(null);

    public Task<TAggregate> RestoreFromSnapshotAsync<TAggregate>(ISnapshot snapshot, CancellationToken token)
        where TAggregate : IAggregateRoot, IAggregateSnapshotSupport, new() => throw new NotSupportedException();
}

[MessageName("InlineProbe.Added")]
public sealed record Added(int Amount) : DomainEvent;
public sealed class ReadModel { public int Count { get; set; } }
[MessageName("Counter")]
public sealed class Counter(Guid id) : AggregateRoot<Guid>(id)
{
    public int Total { get; private set; }
    public void Add() => RaiseEvent(new Added(1));
    protected override bool ApplyEventInternal(IDomainEvent @event)
    {
        if (@event is not Added added) { return false; }
        Total += added.Amount;
        return true;
    }
}

[JsonSerializable(typeof(Added))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
internal sealed partial class ProbeJson : JsonSerializerContext;

// Purpose-built, clone-safe single-document storage. This isolates orchestration from provider AOT support.
internal sealed class ProbeStore : IProjectionStore<ReadModel>, IPositionedProjectionStore<ReadModel>, IProjectionDestinationIdentity
{
    private readonly object _gate = new();
    private long? _position;
    public int Count { get; private set; }
    public int Writes { get; private set; }
    public bool Fail { get; set; }
    public string Identity { get; } = "native-probe/" + Guid.NewGuid().ToString("N");
    public object? GetService(Type type) => type == typeof(IPositionedProjectionStore<ReadModel>) ? this
        : type == typeof(IProjectionDestinationIdentity) ? this
        : type == typeof(IProjectionTenantBoundary) ? ProjectionTenantBoundary.EstateWide : null;
    [RequiresDynamicCode("Matches provider interface; this probe implementation uses typed state only.")]
    [RequiresUnreferencedCode("Matches provider interface; this probe implementation uses typed state only.")]
    public Task<ReadModel?> GetByIdAsync(string id, CancellationToken token)
    { lock (_gate) { return Task.FromResult(_position is null ? null : new ReadModel { Count = Count }); } }
    [RequiresDynamicCode("Matches provider interface; this probe implementation uses typed state only.")]
    [RequiresUnreferencedCode("Matches provider interface; this probe implementation uses typed state only.")]
    public Task<(ReadModel? Projection, ProjectionPosition Position)> GetWithPositionAsync(string id, CancellationToken token)
    { lock (_gate) { return Task.FromResult<(ReadModel?, ProjectionPosition)>((_position is null ? null : new ReadModel { Count = Count }, _position is { } p ? ProjectionPosition.At(p) : default)); } }
    [RequiresDynamicCode("Matches provider interface; this probe implementation uses typed state only.")]
    [RequiresUnreferencedCode("Matches provider interface; this probe implementation uses typed state only.")]
    public Task<ProjectionAdvanceResult> UpsertAtPositionAsync(string id, ReadModel state, long? expectedPosition, long newPosition, long fencingToken, CancellationToken token) =>
        UpsertAtPositionAsync(id, state, expectedPosition, newPosition, token);

    [RequiresDynamicCode("Matches provider interface; this probe implementation uses typed state only.")]
    [RequiresUnreferencedCode("Matches provider interface; this probe implementation uses typed state only.")]
    public Task<ProjectionAdvanceResult> UpsertAtPositionAsync(string id, ReadModel state, long? expectedPosition, long newPosition, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (Fail) { throw new IOException("Simulated destination outage after event commit."); }
            if (_position != expectedPosition) { return Task.FromResult(new ProjectionAdvanceResult(ProjectionAdvanceOutcome.Superseded, _position)); }
            Count = state.Count; _position = newPosition; Writes++;
            return Task.FromResult(new ProjectionAdvanceResult(ProjectionAdvanceOutcome.Applied, newPosition));
        }
    }
    [RequiresDynamicCode("Matches provider interface; typed probe store.")]
    [RequiresUnreferencedCode("Matches provider interface; typed probe store.")]
    public Task UpsertAsync(string id, ReadModel projection, CancellationToken token) => throw new NotSupportedException();
    [RequiresDynamicCode("Matches provider interface; typed probe store.")]
    [RequiresUnreferencedCode("Matches provider interface; typed probe store.")]
    public Task UpsertUnnumberedAsync(string id, ReadModel projection, CancellationToken token) => throw new NotSupportedException();
    public Task DeleteAsync(string id, CancellationToken token) => throw new NotSupportedException();
    [RequiresDynamicCode("Matches provider interface; this probe implementation uses typed state only.")]
    [RequiresUnreferencedCode("Matches provider interface; this probe implementation uses typed state only.")]
    public Task<IReadOnlyList<ReadModel>> QueryAsync(IDictionary<string, object>? filters, QueryOptions? options, CancellationToken token) => throw new NotSupportedException();
    public Task<long> CountAsync(IDictionary<string, object>? filters, CancellationToken token) => throw new NotSupportedException();
    [RequiresDynamicCode("Matches provider interface; this probe implementation uses typed state only.")]
    [RequiresUnreferencedCode("Matches provider interface; this probe implementation uses typed state only.")]
    public Task<ProjectionRefoldResult> RefoldAtPositionAsync(string id, ReadModel projection, long atPosition, CancellationToken token) => throw new NotSupportedException();
    [RequiresDynamicCode("Matches provider interface; this probe implementation uses typed state only.")]
    [RequiresUnreferencedCode("Matches provider interface; this probe implementation uses typed state only.")]
    public Task<ProjectionRebuildResult> RebuildAtPositionAsync(string id, ReadModel projection, long newPosition, CancellationToken token) => throw new NotSupportedException();
    public Task<long?> GetRebuildFenceAsync(CancellationToken cancellationToken) => Task.FromResult<long?>(null);

    public Task<bool> ClearAsync(long? fencingToken, CancellationToken token) => throw new NotSupportedException();
}
