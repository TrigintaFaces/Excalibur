// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

// ============================================================================
// Metapackage Usage Sample
// ============================================================================
//
// Two ways to wire Excalibur for SQL Server:
//
// (A) AddExcaliburSqlServer(...) -- the metapackage (single line)
// (B) AddExcalibur(excalibur =>...) -- granular composition
//
// Both are shown below with identical business behavior. Which one to pick is
// summarized in the README.
//
// ============================================================================

using Excalibur.Dispatch;
using Excalibur.EventSourcing.SqlServer;
using Excalibur.Outbox.SqlServer;
using Excalibur.SqlServer; // Provides ExcaliburSqlServerOptions
using Excalibur.EventSourcing.DependencyInjection;

var mode = Environment.GetEnvironmentVariable("SAMPLE_MODE") ?? "metapackage";
var connection =
	"Server=localhost,1434;Database=EventStore;User Id=sa;Password=YourStrong@Passw0rd;TrustServerCertificate=True";

var builder = WebApplication.CreateBuilder(args);

if (string.Equals(mode, "metapackage", StringComparison.OrdinalIgnoreCase))
{
	// --------------------------------------------------------------------
	// (A) METAPACKAGE -- the single-line setup
	// --------------------------------------------------------------------
	// One call wires the full SqlServer stack:
	// * Dispatch + EventSourcing + Outbox
	// * Inbox, Saga, LeaderElection (toggleable)
	// * Audit (toggleable), and Compliance when you opt in
	// * Data access executors
	//
	// Best choice when you want sensible defaults and the full production
	// stack.

	builder.Services.AddExcaliburSqlServer(sql =>
	{
		sql.ConnectionString = connection;
		sql.UseInbox = true;
		sql.UseSaga = true;
		sql.UseLeaderElection = true;
		sql.UseAuditLogging = true;

		// Compliance is the one component that is off unless you ask for it: it needs an encryption
		// provider and a hashing pepper from your secret manager. See the README for what to add
		// before setting sql.UseCompliance = true.
	});

}
else
{
	// --------------------------------------------------------------------
	// (B) GRANULAR -- compose the pieces you need, one builder at a time
	// --------------------------------------------------------------------
	// Best choice when you want to:
	// * Trim the surface (e.g. no saga/inbox)
	// * Mix providers (e.g. SqlServer ES + Postgres outbox)
	// * Integrate third-party implementations
	// * Hand-tune every subsystem's options

	builder.Services.AddExcalibur(excalibur =>
	{
		excalibur
	   .AddEventSourcing(es =>
		{
			es.UseSqlServer(sql => sql.ConnectionString(connection));
			es.UseIntervalSnapshots(100);
		})
	   .AddOutbox(outbox =>
		{
			outbox.UseSqlServer(sql => sql.ConnectionString(connection));
		});

		// Inbox / Saga / LeaderElection / Compliance / Audit each remain
		// opt-in. Add them by hand only when you need them.
	});
}

// register event types for secure-by-default resolution
builder.Services.AddEventTypesFromAssembly(typeof(Program).Assembly);

// Unhandled exceptions become RFC 9457 Problem Details responses, with the status code taken from
// the exception (404 for ResourceNotFoundException, 409 for ConcurrencyException). Details of a
// 5xx response are hidden outside Development.
builder.Services.AddGlobalExceptionHandler();

var app = builder.Build();

app.UseExceptionHandler();

app.MapGet("/", () => Results.Text(
	$"""
	Metapackage Usage Sample

	Current mode: {mode.ToUpperInvariant()}

	Pick (A) when you want everything wired with sensible defaults:
	SAMPLE_MODE=metapackage dotnet run
	Pick (B) when you want to compose only what you need:
	SAMPLE_MODE=granular dotnet run
	"""));

app.MapGet("/health", () => Results.Ok(new { status = "running", mode }));

app.Run();

// Event sourcing refuses to start when no event type is registered, because no aggregate could then be
// loaded. A real application registers its own events; this one stands in for them.
[MessageName("Sample.CustomerRegistered")]
public sealed record CustomerRegistered(string Name) : DomainEvent;
