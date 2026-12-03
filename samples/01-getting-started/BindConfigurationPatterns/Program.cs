// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

// ============================================================================
// BindConfiguration Patterns Sample
// ============================================================================
//
// This sample demonstrates the four supported patterns for driving Excalibur
// subsystem configuration from IConfiguration:
//
//   1. appsettings.json BindConfiguration("<Section>")          (preferred)
//   2. appsettings.Environment.json overrides                    (per-env)
//   3. Environment-variable overrides (ASPNETCORE_ / ConnectionStrings__)
//   4. IConfiguration.GetConnectionString(...) for connection strings
//
// Run with different environments to see the effect:
//   dotnet run                                       -> Development (default)
//   ASPNETCORE_ENVIRONMENT=Production dotnet run     -> loads Production json
//   ConnectionStrings__EventStore=... dotnet run     -> env-var override
//
// ============================================================================

using System.Text.RegularExpressions;
using Excalibur.Dispatch;
using Excalibur.EventSourcing.SqlServer;
using Excalibur.EventSourcing.SqlServer.DependencyInjection;
using Excalibur.Outbox.SqlServer;

var builder = WebApplication.CreateBuilder(args);

// Environment-variable configuration source is added automatically by
// WebApplication; an explicit AddEnvironmentVariables() is only needed for
// non-default prefixes.

// ----------------------------------------------------------------------------
// 1. Connection strings via IConfiguration.GetConnectionString(...)
// ----------------------------------------------------------------------------
// Reads "ConnectionStrings:EventStore" from appsettings.json and falls back
// through each configuration source (appsettings.Environment.json, env vars,
// user secrets, Azure App Configuration, etc.)

var eventStoreCs = builder.Configuration.GetConnectionString("EventStore")
	?? throw new InvalidOperationException(
		"Missing 'ConnectionStrings:EventStore'. Set it in appsettings.json, " +
		"appsettings.{Environment}.json, or as the ConnectionStrings__EventStore env var.");

// ----------------------------------------------------------------------------
// 2. Every subsystem supports .BindConfiguration("<Section>")
// ----------------------------------------------------------------------------
// Options classes are bound automatically via IOptions<T>. They participate in
// IValidateOptions<T> + ValidateOnStart() so missing / invalid values fail at
// startup rather than at first use.

builder.Services.AddExcalibur(excalibur =>
{
	// ES options (schema, tables, snapshot strategy) come from appsettings.json
	// section "EventSourcing:Sql". You can still override any value in code.
	excalibur.AddEventSourcing(es =>
	{
		es.UseSqlServer(sql => sql.BindConfiguration("EventSourcing:Sql"));
	});

	// Outbox options (polling interval, batch size, retry policy) bound from
	// "Outbox" section.
	excalibur.AddOutbox(outbox =>
	{
		outbox.UseSqlServer(sql => sql.BindConfiguration("Outbox:Sql"));
	});
});

// ConnectionString(), ConnectionStringName(), ConnectionFactory() and BindConfiguration() each select
// where the connection comes from, and the last one called wins. BindConfiguration reads it from the
// bound section, so calling ConnectionString() beside it leaves one of the two without effect. To keep
// the connection string under "ConnectionStrings" and still bind everything else from a section, set it
// on the options after the section is bound.
builder.Services.Configure<SqlServerEventSourcingOptions>(options => options.ConnectionString = eventStoreCs);
builder.Services.Configure<SqlServerOutboxOptions>(options => options.ConnectionString = eventStoreCs);

// Register event types so the serializer resolves them without an assembly scan.
builder.Services.AddEventTypesFromAssembly(typeof(Program).Assembly);

// Unhandled exceptions become RFC 9457 Problem Details responses, with the status code taken from
// the exception (404 for ResourceNotFoundException, 409 for ConcurrencyException). Details of a
// 5xx response are hidden outside Development.
builder.Services.AddGlobalExceptionHandler();

var app = builder.Build();

app.UseExceptionHandler();

app.MapGet("/", (IConfiguration cfg) => ConfigurationReport.Describe(cfg, app.Environment, eventStoreCs));

app.Run();

// Shows which values each configuration source produced, with the password redacted.
internal static class ConfigurationReport
{
	public static IResult Describe(IConfiguration cfg, IHostEnvironment environment, string connectionString) =>
		Results.Json(new
		{
			Environment = environment.EnvironmentName,
			ConnectionString_Preview = PreviewConnectionString(connectionString),
			EventSourcing = cfg.GetSection("EventSourcing").AsEnumerable()
				.Where(kvp => kvp.Value is not null).ToDictionary(k => k.Key, v => v.Value),
			Outbox = cfg.GetSection("Outbox").AsEnumerable()
				.Where(kvp => kvp.Value is not null).ToDictionary(k => k.Key, v => v.Value),
			Message =
				"Change ASPNETCORE_ENVIRONMENT or set ConnectionStrings__EventStore " +
				"to see overrides in effect."
		});

	private static string PreviewConnectionString(string cs) =>
		cs.Contains("Password=", StringComparison.OrdinalIgnoreCase)
			? PasswordRedactor.PasswordRegex().Replace(cs, "Password=***")
			: cs;
}

// Compile-time source-generated regex. Pattern checked at compile time; no
// reflection at startup. Follows the framework pattern from
// AzureKeyVaultCredentialStore / AuditLoggingMiddleware.
internal static partial class PasswordRedactor
{
	[GeneratedRegex(
		@"Password=[^;]+",
		RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture,
		matchTimeoutMilliseconds: 1000)]
	public static partial Regex PasswordRegex();
}

// Event sourcing refuses to start when no event type is registered, because no aggregate could then be
// loaded. A real application registers its own events; this one stands in for them.
[MessageName("Sample.CustomerRegistered")]
public sealed record CustomerRegistered(string Name) : DomainEvent;
