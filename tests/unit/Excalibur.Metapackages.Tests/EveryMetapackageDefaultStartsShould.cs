// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;

using Tests.Shared.Helpers;

namespace Excalibur.Metapackages.Tests;

/// <summary>
/// Locks that every metapackage's default registration starts: a real host, container validation on,
/// start-up validation run.
/// </summary>
/// <remarks>
/// <para>
/// A metapackage exists to be the one call a host makes. A default that registers a component whose
/// prerequisite it cannot supply turns that one call into a host that cannot start, and the registration
/// arms elsewhere in this project cannot see it: registering succeeds, and a container that validates
/// nothing builds.
/// </para>
/// <para>
/// The hosted services are not started. They open connections, and every address here is under the
/// reserved <c>.invalid</c> name, which never resolves, so nothing on this machine is contacted. Each case
/// supplies only what the entry point's signature requires, plus one event type where the stack includes
/// event sourcing: a host with no event type it could ever load is refused by name, and that refusal is
/// the event store's to make, not a defect in the default.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Metapackages")]
public sealed class EveryMetapackageDefaultStartsShould
{
	private const string SqlServer =
		"Server=sqlserver.invalid;Database=app;Integrated Security=true;TrustServerCertificate=true";

	private const string Postgres = "Host=postgres.invalid;Database=app;Username=app";

	private static readonly Dictionary<string, Action<IServiceCollection>> Defaults = new(StringComparer.Ordinal)
	{
		["Excalibur.SqlServer"] = s => s.AddExcaliburSqlServer(
			sql => sql.ConfigureDispatch(NoHandlerScan).ConnectionString = SqlServer),
		["Excalibur.Postgres"] = s => s.AddExcaliburPostgres(
			pg => pg.ConfigureDispatch(NoHandlerScan).ConnectionString = Postgres),
		["Excalibur.Dispatch.SqlServer"] = s => s.AddDispatchWithSqlServer(SqlServer, NoHandlerScan),
		["Excalibur.Dispatch.Postgres"] = s => s.AddDispatchWithPostgres(Postgres, NoHandlerScan),
		["Excalibur.Dispatch.AspNetCore"] = s => s.AddDispatchAspNetCore(NoHandlerScan),
	};

	// Without a dispatch configuration each entry point scans the calling assembly for handlers, which here
	// is this test assembly: its fixture handlers take test-only dependencies, so the scan would measure
	// this project's fixtures and not the metapackage. Everything else is the default.
	private static void NoHandlerScan(Excalibur.Dispatch.Configuration.IDispatchBuilder dispatch)
	{
	}

	/// <summary>Gets one case per metapackage.</summary>
	public static TheoryData<string> Metapackages => [.. Defaults.Keys];

	/// <summary>SAFETY: the default registration builds a validating container and passes start-up validation.</summary>
	/// <param name="metapackage">The metapackage whose default is registered.</param>
	[Theory]
	[MemberData(nameof(Metapackages))]
	public void Start_as_registered_by_default(string metapackage)
	{
		using var host = StartupComposition.Build(services =>
		{
			_ = services.AddEventTypes<SomethingHappened>();
			Defaults[metapackage](services);
		});

		_ = Should.NotThrow(() => host.Services.ValidateStartupGates());
	}

	/// <summary>
	/// LIVENESS: the default is not an empty registration. A stack that registered nothing would start too.
	/// </summary>
	/// <param name="metapackage">The metapackage whose default is registered.</param>
	[Theory]
	[MemberData(nameof(Metapackages))]
	public void Register_the_dispatcher(string metapackage)
	{
		using var host = StartupComposition.Build(services =>
		{
			_ = services.AddEventTypes<SomethingHappened>();
			Defaults[metapackage](services);
		});

		host.Services.GetService<IDispatcher>().ShouldNotBeNull();
	}

	[MessageName("metapackage-default.something-happened")]
	private sealed record SomethingHappened : DomainEvent;
}
