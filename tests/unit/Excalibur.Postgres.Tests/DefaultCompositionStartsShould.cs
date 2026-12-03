// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Compliance;
using Excalibur.Compliance.Erasure;

using Microsoft.Extensions.Options;

using Tests.Shared.Helpers;

namespace Excalibur.Postgres.Tests;

/// <summary>
/// Locks that the PostgreSQL stack starts as registered by default, and that compliance is refused by name
/// when it is turned on without what it needs.
/// </summary>
/// <remarks>
/// Every arm builds a real host with container validation on and runs start-up validation. The hosted
/// services are not started here: they open a connection, and the address below is reserved and never
/// resolves, so nothing on this machine is contacted.
/// </remarks>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait("Component", "Platform")]
public sealed class DefaultCompositionStartsShould
{
	// ".invalid" is reserved and never resolves.
	private const string ConnectionString = "Host=postgres.invalid;Database=app;Username=app";

	/// <summary>SAFETY: a host that sets only the connection string and names its events starts.</summary>
	/// <remarks>
	/// The event type is the one thing the default asks of a host besides the address: event sourcing
	/// refuses, by name, a host that has registered no event type it could ever load.
	/// </remarks>
	[Fact]
	public void Start_with_only_a_connection_string()
	{
		using var host = StartupComposition.Build(services =>
		{
			_ = services.AddEventTypes<SomethingHappened>();
			_ = services.AddExcaliburPostgres(pg => pg.ConnectionString = ConnectionString);
		});

		_ = Should.NotThrow(() => host.Services.ValidateStartupGates());
		using var scope = host.Services.CreateScope();
		scope.ServiceProvider.GetService<ILegalHoldService>().ShouldBeNull("compliance is off unless asked for");
	}

	/// <summary>SAFETY: compliance turned on without a hashing pepper is refused at start-up, naming it.</summary>
	[Fact]
	public void Refuse_compliance_without_a_hashing_pepper_naming_it()
	{
		using var host = StartupComposition.Build(services =>
		{
			_ = services.AddEventTypes<SomethingHappened>();
			_ = services.AddExcaliburPostgres(pg =>
			{
				pg.ConnectionString = ConnectionString;
				pg.UseCompliance = true;
			});
		});

		var error = Should.Throw<OptionsValidationException>(() => host.Services.ValidateStartupGates());

		error.Message.ShouldContain("Pepper is required");
	}

	/// <summary>LIVENESS: compliance turned on with its prerequisite starts, and is registered.</summary>
	[Fact]
	public void Start_with_compliance_on_when_the_pepper_is_supplied()
	{
		using var host = StartupComposition.Build(services =>
		{
			_ = services.AddEventTypes<SomethingHappened>();
			_ = services.Configure<DataSubjectHashingOptions>(o =>
				o.Pepper = "test-only-not-a-secret-0123456789abcdefghij");
			_ = services.AddExcaliburPostgres(pg =>
			{
				pg.ConnectionString = ConnectionString;
				pg.UseCompliance = true;
			});
		});

		_ = Should.NotThrow(() => host.Services.ValidateStartupGates());
		using var scope = host.Services.CreateScope();
		scope.ServiceProvider.GetService<ILegalHoldService>().ShouldNotBeNull();
	}

	[Excalibur.Dispatch.MessageName("postgres-default-composition.something-happened")]
	private sealed record SomethingHappened : Excalibur.Dispatch.DomainEvent;
}
