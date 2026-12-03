// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Compliance;
using Excalibur.Compliance.Erasure;

using Microsoft.Extensions.Options;

using Tests.Shared.Helpers;

namespace Excalibur.SqlServer.Tests;

/// <summary>
/// Locks that the SQL Server stack starts as registered by default, and that compliance is refused by name
/// when it is turned on without what it needs.
/// </summary>
/// <remarks>
/// Every arm builds a real host and runs start-up validation. The hosted services are not started here:
/// they open a connection, and the address below is reserved and never resolves, so nothing on this
/// machine is contacted.
/// </remarks>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait("Component", "Platform")]
public sealed class DefaultCompositionStartsShould
{
	// ".invalid" is reserved and never resolves.
	private const string ConnectionString =
		"Server=sqlserver.invalid;Database=app;Integrated Security=true;TrustServerCertificate=true";

	private const string Pepper = "test-only-not-a-secret-0123456789abcdefghij";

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
			_ = services.AddExcaliburSqlServer(sql => sql.ConnectionString = ConnectionString);
		});

		_ = Should.NotThrow(() => host.Services.ValidateStartupGates());
		host.Services.GetService<IKeyEscrowService>().ShouldBeNull("compliance is off unless asked for");
	}

	/// <summary>
	/// SAFETY: compliance turned on with nothing it needs is refused at start-up, and the refusal names both
	/// prerequisites: the encryption provider with the call that registers one, and the hashing pepper.
	/// </summary>
	/// <remarks>
	/// Built the way a Production host is, with container validation off, because with it on the container
	/// refuses first: see <see cref="Refuse_compliance_without_an_encryption_provider_when_the_container_validates"/>.
	/// </remarks>
	[Fact]
	public void Refuse_compliance_without_its_prerequisites_naming_both()
	{
		using var host = StartupComposition.Build(
			services =>
			{
				_ = services.AddEventTypes<SomethingHappened>();
				_ = services.AddExcaliburSqlServer(sql =>
				{
					sql.ConnectionString = ConnectionString;
					sql.UseCompliance = true;
				});
			},
			validateContainer: false);

		var error = Should.Throw<AggregateException>(() => host.Services.ValidateStartupGates());

		error.InnerExceptions.ShouldAllBe(e => e is OptionsValidationException);
		error.Message.ShouldContain("no IEncryptionProvider is");
		error.Message.ShouldContain("AddComplianceEncryption");
		error.Message.ShouldContain("Pepper is required");
	}

	/// <summary>SAFETY: with the pepper supplied, only the encryption provider is named.</summary>
	[Fact]
	public void Name_only_the_prerequisite_that_is_missing()
	{
		using var host = StartupComposition.Build(
			services =>
			{
				_ = services.AddEventTypes<SomethingHappened>();
				_ = services.Configure<DataSubjectHashingOptions>(o => o.Pepper = Pepper);
				_ = services.AddExcaliburSqlServer(sql =>
				{
					sql.ConnectionString = ConnectionString;
					sql.UseCompliance = true;
				});
			},
			validateContainer: false);

		var error = Should.Throw<OptionsValidationException>(() => host.Services.ValidateStartupGates());

		error.Message.ShouldContain("AddComplianceEncryption");
		error.Message.ShouldNotContain("Pepper");
	}

	/// <summary>SAFETY: a validating container refuses the same host while it is being built.</summary>
	[Fact]
	public void Refuse_compliance_without_an_encryption_provider_when_the_container_validates()
	{
		var error = Should.Throw<AggregateException>(() => StartupComposition.Build(services =>
			services.AddExcaliburSqlServer(sql =>
			{
				sql.ConnectionString = ConnectionString;
				sql.UseCompliance = true;
			})));

		error.ToString().ShouldContain(nameof(IEncryptionProvider));
	}

	/// <summary>LIVENESS: compliance turned on with both prerequisites starts, and is registered.</summary>
	[Fact]
	public void Start_with_compliance_on_when_its_prerequisites_are_supplied()
	{
		using var host = StartupComposition.Build(services =>
		{
			_ = services.AddEventTypes<SomethingHappened>();
			_ = services.AddSingleton(A.Fake<IEncryptionProvider>());
			_ = services.Configure<DataSubjectHashingOptions>(o => o.Pepper = Pepper);
			_ = services.AddExcaliburSqlServer(sql =>
			{
				sql.ConnectionString = ConnectionString;
				sql.UseCompliance = true;
			});
		});

		_ = Should.NotThrow(() => host.Services.ValidateStartupGates());
		host.Services.GetService<IKeyEscrowService>().ShouldNotBeNull();
	}

	[Excalibur.Dispatch.MessageName("sqlserver-default-composition.something-happened")]
	private sealed record SomethingHappened : Excalibur.Dispatch.DomainEvent;
}
