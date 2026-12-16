<p align="center">
  <img src="images/Combined/readme-banner.svg" alt="Excalibur + Dispatch" width="900">
</p>

# Excalibur
<!-- badges -->
[![Build Status](https://img.shields.io/github/actions/workflow/status/TrigintaFaces/Excalibur/ci.yml?branch=main)](https://github.com/TrigintaFaces/Excalibur/actions)
[![Tests](https://img.shields.io/github/actions/workflow/status/TrigintaFaces/Excalibur/ci.yml?label=tests)](https://github.com/TrigintaFaces/Excalibur/actions/workflows/ci.yml)
[![Documentation](https://img.shields.io/badge/docs-excalibur--dispatch.dev-blue.svg)](https://docs.excalibur-dispatch.dev)

[![NuGet](https://img.shields.io/nuget/vpre/Excalibur.Dispatch?logo=nuget&label=Excalibur.Dispatch)](https://www.nuget.org/packages/Excalibur.Dispatch/)
[![Downloads](https://img.shields.io/nuget/dt/Excalibur.Dispatch?logo=nuget)](https://www.nuget.org/packages/Excalibur.Dispatch/)
[![Release Date](https://img.shields.io/github/release-date/TrigintaFaces/Excalibur?style=flat-square)](https://github.com/TrigintaFaces/Excalibur/releases/latest)
<!-- badges -->

**.NET messaging framework with CQRS, event sourcing, and production hosting, built to run trimmed and Native AOT**

**[Read the full documentation](https://docs.excalibur-dispatch.dev/)**

---

## Overview

This repository ships **two cooperating frameworks**:

| Layer | Responsibilities | Primary Packages |
|-------|------------------|------------------|
| **Dispatch (Messaging Core)** | Message contracts, handlers, middleware pipeline, transports, diagnostics hooks, thin ASP.NET Core bridge | `Excalibur.Dispatch`, `Excalibur.Dispatch.Abstractions`, `Excalibur.Dispatch.Hosting.AspNetCore`, `Excalibur.Dispatch.Transport.*`, `Excalibur.Dispatch.Observability` |
| **Excalibur (CQRS + Hosting)** | Aggregates, repositories, event stores, sagas, leader election, compliance, ASP.NET Core & serverless hosting templates | `Excalibur.Domain`, `Excalibur.EventSourcing.*`, `Excalibur.Application`, `Excalibur.Hosting.*`, `Excalibur.Compliance.*`, `Excalibur.LeaderElection.*` |

### What a dispatch costs

A typed dispatch to a `Singleton` handler allocates **24 bytes per message**. A handler registered
`Transient` — the discovery default — adds one handler instance per dispatch, 24 bytes on 64-bit .NET,
for **48 bytes** in total. Measured 2 December 2026 as the median of three independent processes on one
machine; the per-process figures and the limits of that measurement are in its
[proof sheet](benchmarks/baselines/net10.0/dispatch-local-overhead-20261202/README.md).

A handler receives its message context as a **parameter** of `HandleAsync`, so the dispatcher publishes
nothing in order to flow it. Call `AddMessageContextAccessor()` only when code that cannot be handed the
context — a service beneath a handler, for instance — has to read it. The dispatcher then publishes the
context for the duration of the handler, so that a message the handler dispatches next is a child of the
one it is processing — same correlation, causation, tenant and user — without the handler passing
anything. That publication is an `AsyncLocal` write and an execution-context copy per dispatch, and its
cost grows with the number of `AsyncLocal` values your application keeps live. A host that does not
register the accessor pays none of it.

That trade is worth stating plainly, because the quiet direction is the default one. Without the accessor,
a `DispatchAsync(message, cancellationToken)` call made inside a handler starts a **new root** — no tenant,
no correlation inherited — and nothing reports that it happened. Pass `context.CreateChildContext()` to
dispatch a child explicitly, or register the accessor and have it inherited for you.

Start with Dispatch when you need a MediatR-class dispatcher. Layer Excalibur packages on later when you need full CQRS, event sourcing, or production hosting.

---

## NuGet Quick Links

| Package | NuGet |
|--------|-------|
| `Excalibur.Dispatch` | https://www.nuget.org/packages/Excalibur.Dispatch/ |
| `Excalibur.Dispatch.Abstractions` | https://www.nuget.org/packages/Excalibur.Dispatch.Abstractions/ |
| `Excalibur.Dispatch.Hosting.AspNetCore` | https://www.nuget.org/packages/Excalibur.Dispatch.Hosting.AspNetCore/ |
| `Excalibur.Dispatch.Transport.AzureServiceBus` | https://www.nuget.org/packages/Excalibur.Dispatch.Transport.AzureServiceBus/ |
| `Excalibur.Dispatch.Transport.AwsSqs` | https://www.nuget.org/packages/Excalibur.Dispatch.Transport.AwsSqs/ |
| `Excalibur.Dispatch.Transport.Kafka` | https://www.nuget.org/packages/Excalibur.Dispatch.Transport.Kafka/ |
| `Excalibur.Dispatch.Transport.RabbitMQ` | https://www.nuget.org/packages/Excalibur.Dispatch.Transport.RabbitMQ/ |
| `Excalibur.Dispatch.Transport.GooglePubSub` | https://www.nuget.org/packages/Excalibur.Dispatch.Transport.GooglePubSub/ |
| `Excalibur.Dispatch.Transport.Grpc` | https://www.nuget.org/packages/Excalibur.Dispatch.Transport.Grpc/ |
| `Excalibur.Dispatch.SourceGenerators` | https://www.nuget.org/packages/Excalibur.Dispatch.SourceGenerators/ |
| `Excalibur.EventSourcing` | https://www.nuget.org/packages/Excalibur.EventSourcing/ |
| `Excalibur.Hosting.Web` | https://www.nuget.org/packages/Excalibur.Hosting.Web/ |

---

## Quick Start

### 1. Dispatch-Only Messaging

Install the core messaging packages and register handlers:

```bash
dotnet add package Excalibur.Dispatch
```

```csharp
using Excalibur.Dispatch;

using Microsoft.AspNetCore.Builder;
var builder = WebApplication.CreateBuilder(args);

// Register Dispatch with handler auto-discovery
builder.Services.AddDispatch(typeof(Program).Assembly);

var app = builder.Build();
app.MapPost("/orders", async (CreateOrder command, IDispatcher dispatcher, CancellationToken ct) =>
{
    var result = await dispatcher.DispatchAsync(command, ct);
    return result.Succeeded ? Results.Accepted() : Results.BadRequest(result.ErrorMessage);
});

app.Run();

// Define an action (command)
public record CreateOrder(string CustomerId, List<string> Items) : IDispatchAction;

// Handle it
public sealed class CreateOrderHandler : IActionHandler<CreateOrder>
{
    public ValueTask HandleAsync(CreateOrder action, IMessageContext context, CancellationToken cancellationToken)
    {
        // Your business logic here
        return ValueTask.CompletedTask;
    }
}
```

The hand-written endpoint above is one of three ways to get from an HTTP request to a handler. They mix
freely in the same application — pick per endpoint.

#### Declarative route registration

`Excalibur.Dispatch.Hosting.AspNetCore` registers the route, binds the wire contract, builds the action and
maps the result, so the endpoint carries no plumbing. The status code comes from the dispatch result rather
than from the registration:

```bash
dotnet add package Excalibur.Dispatch.Hosting.AspNetCore
```

```csharp
using Excalibur.Dispatch.Hosting.AspNetCore;

app.MapGroup("/orders")
   .DispatchPostAction<CreateOrderRequest, CreateOrder>(
       "/",
       static (request, _) => new CreateOrder(request.CustomerId, request.Items));

// The wire contract stays a separate type from the action
public record CreateOrderRequest(string CustomerId, List<string> Items);
```

`DispatchGetAction`, `DispatchPutAction` and `DispatchPostEvent` are the siblings, and a
`<TRequest, TAction, TResponse>` overload returns the handler's value as `200 OK`. Every overload takes an
optional `responseHandler` when you want your own mapping; without one, `ToHttpResult()` maps the result —
the value on success, `403` on an authorization failure, `400` on validation, `ProblemDetails` when the
failure carries them, `500` otherwise.

**These overloads bind parameters reflectively and are not Native AOT or trimming safe** — they declare that
with `[RequiresDynamicCode]` / `[RequiresUnreferencedCode]`. Under AOT, use a hand-written endpoint.

#### Railway-oriented composition

`Map`, `Bind`, `Match` and `Tap` compose over `IMessageResult<T>` — and over `Task<IMessageResult<T>>`, so
there is no intermediate `await`. Each short-circuits on failure and carries the original `ProblemDetails`
through, so the success path reads as one expression with no error branches inside it:

```csharp
app.MapGet("/orders/{id:guid}", async (
    Guid id, IDispatcher dispatcher, ILogger<Program> logger, CancellationToken ct) =>
    await dispatcher.DispatchAsync(new GetOrder(id), ct)
        .Tap(order => logger.LogInformation("Order {OrderId} read", order.Id))
        .Map(order => new OrderResponse(order.Id, order.Total))
        .Match(
            onSuccess: response => Results.Ok(response),
            onFailure: problem => Results.Problem(problem?.Detail, statusCode: problem?.Status)));
```

`MapAsync` / `BindAsync` / `TapAsync` / `MatchAsync` take async callbacks; `GetValueOrDefault` and
`GetValueOrThrow` leave the chain. Full reference:
[Results and errors](docs-site/docs/core-concepts/results-and-errors.md).

### 2. Add Excalibur for CQRS + Hosting

Bring in Excalibur when you need aggregates, event stores, or opinionated hosting:

```bash
dotnet add package Excalibur.Domain
dotnet add package Excalibur.EventSourcing
dotnet add package Excalibur.EventSourcing.SqlServer
dotnet add package Excalibur.Outbox.SqlServer
dotnet add package Excalibur.Hosting.Web
```

```csharp
using Excalibur.EventSourcing.SqlServer;
using Excalibur.Outbox.SqlServer;

var connectionString = builder.Configuration.GetConnectionString("Default")!;

// The composable entry point. Excalibur.Dispatch.SqlServer / .Postgres (AddDispatchWithSqlServer,
// AddDispatchWithPostgres) and Excalibur.SqlServer / .Postgres (AddExcaliburSqlServer, AddExcaliburPostgres)
// wrap it; see "Which entry point?" in the pick-your-stack guide.
builder.Services.AddDispatch(typeof(Program).Assembly);
builder.Services.AddExcalibur(x => x
    .AddEventSourcing(es => es.UseSqlServer(sql => sql.ConnectionString(connectionString)))
    .AddOutbox(outbox => outbox.UseSqlServer(sql => sql.ConnectionString(connectionString))));
```

Changing provider is one word. Install that provider's package and replace `UseSqlServer` with
`UsePostgres`, `UseOracle`, `UseMongoDB`, `UseCosmosDb`, `UseDynamoDb`, `UseFirestore`, `UseRedis` or
`UseSqlite` — every provider offers the same call, and the outbox builder adds `UseElasticSearch` and
`UseMarten`. Some providers place that extension in their own namespace rather than
`Microsoft.Extensions.DependencyInjection`, so follow the `using` your chosen package declares.

`Excalibur.EventSourcing.InMemory` (`AddInMemoryEventStore()`) exists for tests and local spikes. It keeps
nothing across a restart, so it is not a starting point for a deployed application.

You continue to dispatch messages through `IDispatcher`; Excalibur layers domain modeling, persistence, and
compliance features on top.

### 3. Run the Samples

| Sample | Purpose |
|--------|---------|
| [`HelloDispatch`](samples/01-getting-started/HelloDispatch/README.md) | The smallest thing that dispatches a message |
| [`DispatchOnly`](samples/01-getting-started/DispatchOnly/README.md) | Pure Dispatch usage with no Excalibur dependencies |
| [`WebApiQuickStart`](samples/01-getting-started/WebApiQuickStart/README.md) | Dispatch behind an ASP.NET Core Web API |
| [`EventSourcingIntro`](samples/01-getting-started/EventSourcingIntro/README.md) | Aggregates and an event store, built on Dispatch |

---

## Package Families

| Family | Packages | Notes |
|--------|----------|-------|
| **Dispatch Core** | `Excalibur.Dispatch`, `Excalibur.Dispatch.Abstractions`, `Excalibur.Dispatch.Hosting.AspNetCore`, `Excalibur.Dispatch.Middleware.*`, `Excalibur.Dispatch.Observability` | Messaging primitives, pipeline, analytics, and the thin hosting bridge. |
| **Dispatch Transports** | `Excalibur.Dispatch.Transport.AzureServiceBus`, `Excalibur.Dispatch.Transport.AwsSqs`, `Excalibur.Dispatch.Transport.Kafka`, `Excalibur.Dispatch.Transport.RabbitMQ`, `Excalibur.Dispatch.Transport.GooglePubSub`, `Excalibur.Dispatch.Transport.Grpc`, `Excalibur.Dispatch.Transport.InMemory` | Bring only the transports you need; no domain logic included. |
| **Excalibur Domain/CQRS** | `Excalibur.Domain`, `Excalibur.EventSourcing`, `Excalibur.EventSourcing.*`, `Excalibur.Saga.*` | Aggregates, repositories, snapshots, sagas, and serialization helpers (`EventTypeNameHelper`). |
| **Excalibur Hosting** | `Excalibur.Hosting.Web`, `Excalibur.Hosting.AzureFunctions`, `Excalibur.Hosting.AwsLambda`, `Excalibur.Hosting.GoogleCloudFunctions` | Opinionated hosting templates that compose Dispatch + Excalibur. |
| **Compliance & Coordination** | `Excalibur.Compliance.*`, `Excalibur.AuditLogging.*`, `Excalibur.LeaderElection.*` | Audit logging, masking, key escrow, leader election, and cross-cutting governance. |

The table above names the entry points rather than the whole set; every package is published on NuGet under the `Excalibur.` prefix.

---

## Performance

Dispatch is built for low allocation and predictable latency on the local dispatch path. The
figures below are measurements taken on one machine under stated conditions. They are not
guarantees, and the only number that matters for your service is the one you measure in it.

Each figure names the runtime it was taken on, and none is described as current. That is because the two
axes decay differently, and we have measured it: MediatR 12.5.0, the same pinned version running unchanged
code, moved by **up to 35% in latency** between .NET 10.0.12 and 10.0.15 while its allocation stayed
**byte-identical**. So **allocation figures are durable across runtime patches**, and **latency figures are
bound to the runtime named beside them** — comparable only to figures from that same runtime.

### Native AOT size and cold start — November 24, 2026

The [HelloAot sample](samples/10-aot/HelloAot/) (one event, one handler, generated registration), published
for `win-x64` with .NET SDK 10.0.404 and run 15 times on one Windows 11 developer machine that was also
running other builds:

| Build | Executable | Process start to first dispatch | Launch to exit |
|-------|-----------:|--------------------------------:|---------------:|
| Native AOT | 6.7 MB, self-contained | median 78 ms (min 43) | median 303 ms (min 183) |
| JIT, framework-dependent | 4 MB plus the shared runtime | median 437 ms (min 353) | median 866 ms (min 457) |

```bash
dotnet publish samples/10-aot/HelloAot -c Release -r win-x64 -p:BuildExamplesAndTests=true -o out/aot
dotnet publish samples/10-aot/HelloAot -c Release -r win-x64 --self-contained false -p:PublishAot=false -p:BuildExamplesAndTests=true -o out/jit
```

Not measured: Linux, a cloud function host, or memory. The sample's README has the method.

### Verified component measurement — November 4, 2026

A matched managed WarmPath query experiment measured **20.8–23.3% lower process-mean time**
after the pooled metadata change in two held-out confirmation pairs, with **192 B/op unchanged**.
This applies to that component fixture, not the historical typed-query table below, competitor
rankings, or production DataProcessing throughput. The paired timing interval is wide; controls
do not establish environmental equivalence. See the [measurement report](docs/performance/pooled-metadata-query-2026-11-04.md)
for exact workloads, source hashes, runtime, commands, uncertainty and raw evidence. Actual
NativeAOT correctness checks are recorded separately from these managed timings. The
original aggregation record retains its earlier pending status.

### Local dispatch overhead — December 2, 2026

Median of three independent processes per fixture. BenchmarkDotNet 0.15.8, warm-path job, in-process emit
toolchain; .NET 10.0.15, SDK 10.0.404, x64 RyuJIT; Intel Core i9-14900K, Windows 11 build 26300.9974.
These measure the **default** registration — no `IMessageContextAccessor`, so the dispatcher publishes
nothing to flow the context.

| Path | Latency | Allocation |
|---|---:|---:|
| Single command | ~76 ns | **48 B** |
| Single command, singleton promotion configured | ~63 ns | **24 B** |
| Typed query, default pipeline | ~90 ns | **48 B** |
| Typed query, context-less overload | ~91 ns | **48 B** |
| Typed query, singleton promotion configured | ~76 ns | **24 B** |

The command handler is a no-op; query handlers double the input ID. These fixtures measure dispatch and
completion overhead rather than application work. Allocation was byte-identical across all three
processes of every fixture. A sixth fixture, the strict direct-local command profile, measured 71–143 ns
between processes; it is recorded as inconclusive rather than summarised into a single figure.

**Allocation fell against the October figures below, and that comparison is sound**: MediatR 12.5.0 —
unchanged third-party code at a pinned version — allocated byte-identical 152 B and 224 B in both epochs.
**Latency is not comparable between the two epochs**: that same unchanged peer moved by up to 35% across
them, because the runtime moved from 10.0.12 to 10.0.15, so no speed change is claimed here.

Per-process figures, binary hashes, the exact commands and the full limits of the run:
[proof sheet](benchmarks/baselines/net10.0/dispatch-local-overhead-20261202/README.md).

### Historical local dispatch observations — October 19, 2026

Median of independent processes: commands and queries measured 19 October 2026. BenchmarkDotNet 0.15.8, adaptive
warm-path job, in-process emit toolchain; .NET 10.0.12, SDK 10.0.401, x64 RyuJIT; Intel Core
i9-14900K, Windows 11 build 26300.9711. Rounded to the precision the between-process spread
supports.

Each row comes from three separate original-observation processes. Query rows use
the runtime files selected for that October 19 measurement after the fixture rental-lifecycle repair. They do
not certify the entire rebuilt checkout or actual NativeAOT performance. The
earlier isolated-marker query experiment remains dated history. These observations
predate subsequent framework changes and do not establish current-source performance.

| Path | Latency | Allocation |
|---|---:|---:|
| Single command | **~65 ns** | **96 B** |
| Typed query, default pipeline | **~136 ns** | **288 B** |
| Typed query, context-less overload | ~146 ns | 288 B |
| Typed query, singleton promotion configured | ~149 ns | 288 B |

The command handler is a no-op; query handlers double the input ID. These fixtures
measure dispatch and completion overhead rather than application work. Query timing
increased from the earlier isolated experiment on both peers; its cause remains
unresolved. Historical allocation attribution is described below.

These figures measure Excalibur's overhead and do not establish a competitive ranking.
Comparative fixtures live in `benchmarks/Excalibur.Dispatch.Benchmarks`; their results remain
pending validation of equivalent completed work, matched runtime and job settings, and documented
library configurations. Comparisons must disclose versions, project affiliation, raw results and
failures so others can reproduce and challenge them. Measure your own workload before choosing
a framework.

Full records, with per-process figures and the retained distribution warnings:
[benchmark results](docs-site/docs/performance/competitor-comparison.md).


### Historical allocation attribution

These allocations describe the historical fixture and environment, not a universal floor.
Earlier diagnostic notes attributed 72 B of a 96 B command result to ambient-context
publication and reported approximately 160 B with one additional `AsyncLocal` value
and 992 B with fifteen. That attribution and scaling have not been re-established
for the current source and runtime; measure the complete application workload.

Two things have since changed and both bear on reading those older figures. The command fixture now
allocates 48 B rather than 96 B, so the 96 B total the attribution was computed against no longer holds.
And ambient publication is opt-in: a host that has not called `AddMessageContextAccessor()` performs no
`AsyncLocal` write per dispatch, so the per-`AsyncLocal` scaling above applies only to hosts that have
registered the accessor.

### Earlier measurements, and what has not been re-measured

The command and query figures above replace the corresponding rows of a September 2026
comparison epoch, which measured a single command at 45.6 ns before a correction that restored
default correlation and causation initialization. That epoch is not a baseline for the current
source.

Its notification, multi-middleware pipeline and concurrent-batch comparisons are preserved
in [`benchmarks/BENCHMARKS.md`](benchmarks/BENCHMARKS.md) with their own conditions.
Later, separately scoped October observations do not refresh those September comparisons.
They describe that epoch's code. Do not quote them as current.

### Reading any of these numbers

- **Allocations in the local-overhead table were byte-identical per method across processes.**
  The October 19 command observations ranged from 58.10 to 65.27 ns (about 12.3% maximum/minimum spread). The October 19 query process
  ranges were 134–141 ns (default), 144–147 ns (context-less) and 143–153 ns
  (promotion configured). BenchmarkDotNet's error describes spread within one
  process, not reproducibility between processes; these observations establish no
  stable latency.
- **These fixture calls omit an extra `async` wrapper.** Wrapper allocation depends on the exact
  call shape, completion path and runtime. These observations do not establish a universal byte
  cost for an async frame or your own `await`.
- **No sustained-throughput, percentile or cold-start claim follows from these fixtures.** They are
  warm, in-process, single-operation measurements. The command handler is a no-op;
  query handlers double an input ID.

> MediatR is a trademark of its owner. It is named here only to describe API compatibility; no
> affiliation or endorsement is implied.

### Performance-related implementation features

- **C# 12 interceptors** -- compile-time dispatch resolution
- **Static pipelines** -- pre-built execution chains for message types whose route is known
- **Auto-freeze on startup** -- applied by default; no configuration required
- **LightMode** -- disables correlation-ID generation while preserving ambient message-context flow for nested dispatch; measure its performance effect for your workload


### Quick Configuration

```csharp
using Excalibur.Dispatch.Options.Configuration;

// Default registration; measure performance in the application
services.AddDispatch();

// Opt-out for development (if needed)
services.Configure<DispatchOptions>(o => o.CrossCutting.Performance.AutoFreezeOnStart = false);
```

For detailed benchmarks, methodology caveats, and raw reports, see:
- [Benchmark results](docs-site/docs/performance/competitor-comparison.md)
- `benchmarks/baselines/net10.0/dispatch-comparative-20260905/` (historical September 5 comparison epoch)
- `benchmarks/baselines/net10.0/dispatch-warmpath-20260905-lean/` (separate post-correction command measurements)
- `benchmarks/runs/BenchmarkDotNet.Artifacts/run-*/` (per-invocation compatibility-runner artifacts; not automatically validated published evidence)
- `benchmarks/experiments/` (auto-optimize experiment logs)

---

## Status & Testing

- **NuGet packages** across Dispatch, Excalibur, and hosting families: the published set is the projects in `eng/ci/shards/ShippingOnly.slnf`, so count it there rather than trusting a number here (`dotnet pack eng/ci/shards/ShippingOnly.slnf` produced 194 packages on 2026-11-24). `git ls-files 'src/**/*.csproj'` is larger because it also lists analyzers, code fixes and other projects that ship inside another package
- **Supported framework:** .NET 10.0 (LTS)
- **Historical compatibility declarations:** earlier documentation reported `IsAotCompatible=true` for 148 of 194 packages; that inventory is undated here and is not a current recount or native execution certification. See the [NativeAOT verification scope](docs-site/docs/advanced/native-aot.md#verification-scope).
- **Over 100,000 automated tests** across the CI shards (unit, integration, functional, conformance, performance)
- **14 Roslyn source generators** for AOT-safe handler registration, serialization, and saga coordination

Run the full suite locally:

```bash
dotnet build Excalibur.sln -p:BuildExamplesAndTests=true
dotnet test Excalibur.sln
```

---

## Legal Notice

> **Important**: This framework provides **tools and functionality** to assist with building applications, including compliance-assistance features (audit logging, event sourcing, GDPR helpers). However, use of this framework does **NOT** guarantee compliance with any law or regulation.

**You remain solely responsible for**:
- Ensuring your applications comply with all applicable laws and regulations
- Conducting independent compliance testing and validation
- Obtaining required certifications, audits, and approvals
- Engaging qualified legal and compliance professionals

**The framework is provided "AS IS" without warranty.**

## License

You may use Excalibur under the **Excalibur License 1.1**, **AGPL-3.0-or-later**, or **SSPL-1.0** — your
choice ([LICENSE](LICENSE)). Under the Excalibur License you may build, sell, host and support your own
applications on the framework, including commercially. You may not resell the framework itself or
offer it to others as a hosted service. See the [plain-language summary](docs-site/docs/legal/index.md)
and the full texts in [`licenses/`](licenses/).

There is no licence key, no activation step, and no per-message, per-endpoint or per-seat metering.
Building, shipping and operating your own applications on Excalibur costs nothing — including
commercially, and including when you run those applications as a hosted service for your own
customers. The restrictions are on the framework itself, not on what you build with it.

---

## Support

Need help? See [SUPPORT.md](SUPPORT.md) for:
- Support channels (GitHub Discussions, Issues, Security Advisories)
- Response time expectations
- Supported .NET versions and provider tiers
- Security vulnerability reporting

---

## Contributing

1. Keep documentation in `docs-site/` (consumers) in sync.
2. See [CONTRIBUTING.md](CONTRIBUTING.md) for coding standards, test expectations, and review gates.
