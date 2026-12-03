// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

// ============================================================================
// Multi-Tenant Event Sourcing Sample
// ============================================================================
//
// This sample shows how to run Excalibur event sourcing in a multi-tenant
// configuration with:
//
// 1. A per-tenant shard map (ITenantShardMap)
// 2. Per-tenant database routing (UseSqlServerTenantEventStore)
// 3. Tenant-scoped aggregate operations (IEventSourcedRepository is scoped
// per-request, the routing decorator picks the right shard)
//
// Isolation models available:
// * Database per tenant -- full isolation, simplest compliance story
// * Schema per tenant -- same database, different schema
// * Row-level (tenant id) -- single schema, tenantId column discriminator
//
// Tradeoffs are in the README.
//
// ============================================================================

using Excalibur.A3.Audit;
using Excalibur.Application;
using Excalibur.Data.Sharding;
using Excalibur.Dispatch;
using Excalibur.Dispatch.Messaging;
using Excalibur.Domain;
using Excalibur.EventSourcing.DependencyInjection;
using Excalibur.EventSourcing.SqlServer;
using Excalibur.MultiTenancy;

using Microsoft.Extensions.DependencyInjection.Extensions;

using MultiTenantEventSourcing.Audit;
using MultiTenantEventSourcing.Commands;
using MultiTenantEventSourcing.Domain;

var builder = WebApplication.CreateBuilder(args);

// ----------------------------------------------------------------------------
// 1. Declare the shards this deployment serves
// ----------------------------------------------------------------------------
// Each shard has its own connection string; ADO.NET manages connection pooling
// per-string automatically. Schema-per-tenant can be expressed via SchemaName.

var shards = new Dictionary<string, ShardInfo>(StringComparer.Ordinal)
{
	["shard-eu-1"] = new ShardInfo(
 ShardId: "shard-eu-1",
 ConnectionString: builder.Configuration.GetConnectionString("TenantEu")
     ?? throw new InvalidOperationException("Configure ConnectionStrings:TenantEu."),
 SchemaName: "dbo",
 Region: "eu-west-1"),
	["shard-us-1"] = new ShardInfo(
 ShardId: "shard-us-1",
 ConnectionString: builder.Configuration.GetConnectionString("TenantUs")
     ?? throw new InvalidOperationException("Configure ConnectionStrings:TenantUs."),
 SchemaName: "dbo",
 Region: "us-east-1")
};

var tenantToShardId = new Dictionary<string, string>(StringComparer.Ordinal)
{
	["tenant-acme"] = "shard-us-1",
	["tenant-contoso"] = "shard-eu-1",
	["tenant-globex"] = "shard-us-1",
	// These are separate tenant identities, not aliases for tenant-acme.
	["Tenant-acme"] = "shard-eu-1",
	["tenant-acme "] = "shard-eu-1"
};

builder.Services.AddInMemoryTenantShardMap(shards, tenantToShardId);

// ----------------------------------------------------------------------------
// 1a. Dispatch pipeline + per-request tenant resolution
// ----------------------------------------------------------------------------
// Register dispatch handlers from this assembly so
// CreateTenantOrderHandler is discovered.
builder.Services.AddDispatch(typeof(Program).Assembly);

// register event types for secure-by-default resolution
builder.Services.AddEventTypesFromAssembly(typeof(Program).Assembly);

// Register the ambient ITenantContext. The per-request tenant is established
// from the X-Tenant-Id header by the BeginScope middleware below; the routing
// decorator (TenantRoutingEventStore) reads ITenantContext on every IEventStore
// operation and picks the matching shard via ITenantStoreResolver<IEventStore>.
builder.Services.AddTenantContext();

// Audit pipeline — commands mark IAmAuditable, AuditMiddleware builds
// ActivityAudited records with TenantId flowing end-to-end, publisher writes
// to InMemoryAuditStore so GET /audit/recent is observable. The ambient tenant
// established per request flows into every audit record via ITenantContext.
builder.Services.AddExcalibur(excalibur => excalibur.AddAudit());
builder.Services.AddSingleton<InMemoryAuditStore>();
builder.Services.AddSingleton<IAuditMessagePublisher, InMemoryAuditMessagePublisher>();

// ----------------------------------------------------------------------------
// 2. Wire Excalibur event sourcing + enable tenant sharding
// ----------------------------------------------------------------------------

builder.Services.AddExcalibur(excalibur =>
{
	excalibur.AddEventSourcing(es =>
	{
		// Database-per-tenant: every store that holds tenant rows must live in the tenant's shard. Only the
		// event store routes by shard, so this sample registers no shared SQL Server store (no UseSqlServer)
		// and no snapshots: a shared snapshot store would write every EU tenant's snapshots to the US shard's
		// database, and AddMultiTenancy's sharding strategy refuses to start with one registered.

		// Register the aggregate type.
		es.AddRepository<TenantScopedOrder, Guid>(id => new TenantScopedOrder(id));

		// Both default store aliases select the same router. Unknown tenants must fail;
		// do not configure a fallback shard for this sample.
		es.EnableTenantSharding(opts =>
		{
			opts.DefaultShardId = null;
		});

		// SQL Server provider for tenant-aware resolution.
		es.UseSqlServerTenantEventStore();
	});
});

builder.Services.AddMultiTenancy(options => options.Strategy = TenantIsolationStrategy.Sharding);

// Unhandled exceptions become RFC 9457 Problem Details responses, with the status code taken from
// the exception (404 for ResourceNotFoundException, 409 for ConcurrencyException). Details of a
// 5xx response are hidden outside Development.
builder.Services.AddGlobalExceptionHandler();

var app = builder.Build();

app.UseExceptionHandler();

// Establish the ambient tenant for the request from the X-Tenant-Id header.
// ITenantContext (and every tenant-aware component) reads this via BeginScope.
app.Use(async (context, next) =>
{
	var tenant = context.Request.Headers["X-Tenant-Id"].FirstOrDefault();
	using (TenantContextHolder.BeginScope(tenant))
	{
		await next().ConfigureAwait(false);
	}
});

// ----------------------------------------------------------------------------
// 3. Example: inspect the tenant-to-shard mapping
// ----------------------------------------------------------------------------

app.MapGet("/shards", (ITenantShardMap map) => Results.Json(new
{
	RegisteredShards = map.GetRegisteredShardIds()
}));

app.MapGet("/shards/{tenantId}", (string tenantId, ITenantShardMap map) =>
{
	try
	{
		var info = map.GetShardInfo(tenantId);
		return Results.Ok(new
		{
			TenantId = tenantId,
			info.ShardId,
			info.SchemaName,
			info.Region,
			ConnectionStringLength = info.ConnectionString.Length // don't leak credentials
		});
	}
	catch (TenantShardNotFoundException)
	{
		return Results.NotFound(new { TenantId = tenantId, Message = "No shard mapped." });
	}
});

// ----------------------------------------------------------------------------
// 4. POST /orders — exercises TenantRoutingEventStore per-operation shard pick
// ----------------------------------------------------------------------------
// Flow:
// 1. Client sends POST /orders with `X-Tenant-Id: tenant-acme` header.
// 2. The BeginScope middleware establishes the ambient tenant from the header.
// 3. IDispatcher dispatches CreateTenantOrderCommand.
// 4. CreateTenantOrderHandler asks IEventSourcedRepository<TenantScopedOrder, Guid>
// to save the aggregate; internally the TenantRoutingEventStore decorator
// resolves ITenantShardMap[tenantId] and writes events to that shard.
// 5. The handler logs `shard-per-operation` so the routing is observable.
app.MapPost("/orders", async (
	CreateOrderRequest body,
	HttpContext context,
	IDispatcher dispatcher,
	CancellationToken ct) =>
{
	ArgumentNullException.ThrowIfNull(body);
	ArgumentNullException.ThrowIfNull(context);

	var tenantHeader = context.Request.Headers["X-Tenant-Id"].FirstOrDefault();
	var command = new CreateTenantOrderCommand(Guid.NewGuid(), tenantHeader)
	{
		Total = body.Total,
	};

	var result = await dispatcher
.DispatchAsync<CreateTenantOrderCommand, Guid>(command, ct)
.ConfigureAwait(false);

	if (!result.Succeeded)
	{
		return result.ProblemDetails is { } problem
		? Results.Problem(detail: problem.Detail, statusCode: problem.Status ?? 500, title: problem.Title)
	   : Results.Problem(detail: result.ErrorMessage, statusCode: 500);
	}

	return Results.Created($"/orders/{result.ReturnValue}", new { OrderId = result.ReturnValue });
});

// Audit trail — one record per IAmAuditable dispatch, including tenant id.
app.MapGet("/audit/recent", (InMemoryAuditStore store, int? take) =>
{
	var records = store.TakeRecent(take ?? 20);
	return Results.Ok(records.Select(r => new
	{
		r.ActivityName,
		r.StatusCode,
		r.CorrelationId,
		r.TenantId,
		r.UserName,
		r.ApplicationName,
		r.ActivityTimestamp,
		HasException = r.Exception is not null,
	}));
});

app.MapGet("/", () => Results.Text(
	"""
	Multi-tenant event sourcing sample. Endpoints:

	GET /shards list registered shards
	GET /shards/{tenantId} shard mapping for a tenant
	POST /orders (header X-Tenant-Id:...) dispatch CreateTenantOrderCommand
	-> TenantRoutingEventStore picks shard
	-> shard-per-operation logged

	Try:
	curl -X POST http://localhost:5000/orders \
	-H 'Content-Type: application/json' \
	-H 'X-Tenant-Id: tenant-acme' \
	-d '{"total": 125.50}'

	The X-Tenant-Id header drives the ambient ITenantContext; the same mechanism
	applies to any transport — JWT claim, subdomain, gRPC metadata, etc.
	"""));

await app.RunAsync().ConfigureAwait(false);
