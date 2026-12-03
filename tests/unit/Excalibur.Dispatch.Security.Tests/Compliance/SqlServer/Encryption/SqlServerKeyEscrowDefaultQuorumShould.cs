// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Compliance.SqlServer;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Security.Tests.Compliance.SqlServer.Encryption;

/// <summary>
/// The SQL Server escrow's configured default quorum is resolved and checked before anything is read from
/// the database, so these arms need no server: the refusal is the observation that the default was applied.
/// Recovery with the default quorum on a real server is covered by the integration suite.
/// </summary>
[Trait("Category", TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Security)]
public sealed class SqlServerKeyEscrowDefaultQuorumShould
{
	// Never dialled: every arm is refused before a connection is opened.
	private const string ConnectionString = "Server=unused.invalid;Database=unused;";

	/// <summary>
	/// A count of 3 holds the shipped default threshold of 3 and cannot hold a configured 4, so the refusal
	/// proves the configured threshold, not a fixed one, was applied.
	/// </summary>
	[Fact]
	public async Task Apply_the_configured_default_threshold_when_the_caller_names_none()
	{
		using var sut = Create(o => o.DefaultThreshold = 4);

		var thrown = await Should.ThrowAsync<ArgumentOutOfRangeException>(
			() => sut.GenerateRecoveryTokensAsync("key-1", 3, null, null, CancellationToken.None));

		thrown.ParamName.ShouldBe("threshold");
	}

	/// <summary>
	/// A threshold of 5 fits the shipped default count of 5 and cannot fit a configured 4.
	/// </summary>
	[Fact]
	public async Task Apply_the_configured_default_custodian_count_when_the_caller_names_none()
	{
		using var sut = Create(o => o.DefaultCustodianCount = 4);

		_ = await Should.ThrowAsync<ArgumentOutOfRangeException>(
			() => sut.GenerateRecoveryTokensAsync("key-1", null, 5, null, CancellationToken.None));
	}

	/// <summary>More than 255 shares is refused up front rather than after the escrow is read.</summary>
	[Fact]
	public async Task Refuse_more_shares_than_the_scheme_can_produce()
	{
		using var sut = Create(_ => { });

		_ = await Should.ThrowAsync<ArgumentOutOfRangeException>(
			() => sut.GenerateRecoveryTokensAsync("key-1", 256, 3, null, CancellationToken.None));
	}

	/// <summary>A default quorum the scheme cannot produce is refused when the host starts.</summary>
	[Theory]
	[InlineData(1, 5)]
	[InlineData(4, 3)]
	[InlineData(3, 256)]
	public void Refuse_an_impossible_default_quorum_at_start_up(int threshold, int custodians)
	{
		using var provider = BuildProvider(services => services.AddSqlServerKeyEscrow(o =>
		{
			o.ConnectionString = ConnectionString;
			o.DefaultThreshold = threshold;
			o.DefaultCustodianCount = custodians;
		}));

		_ = Should.Throw<OptionsValidationException>(
			() => provider.GetRequiredService<IOptions<SqlServerKeyEscrowOptions>>().Value);
	}

	/// <summary>LIVENESS. The shipped defaults and a valid non-default quorum both start.</summary>
	[Theory]
	[InlineData(3, 5)]
	[InlineData(2, 2)]
	[InlineData(200, 255)]
	public void Admit_a_valid_default_quorum_at_start_up(int threshold, int custodians)
	{
		using var provider = BuildProvider(services => services.AddSqlServerKeyEscrow(o =>
		{
			o.ConnectionString = ConnectionString;
			o.DefaultThreshold = threshold;
			o.DefaultCustodianCount = custodians;
		}));

		provider.GetRequiredService<IOptions<SqlServerKeyEscrowOptions>>().Value.DefaultThreshold.ShouldBe(threshold);
	}

	/// <summary>The default quorum binds from configuration and reaches the service that applies it.</summary>
	[Fact]
	public async Task Bind_the_default_quorum_from_configuration()
	{
		var configuration = new ConfigurationBuilder()
			.AddInMemoryCollection(new Dictionary<string, string?>
			{
				["ConnectionString"] = ConnectionString,
				["DefaultThreshold"] = "4",
				["DefaultCustodianCount"] = "6",
			})
			.Build();
		using var provider = BuildProvider(services => services.AddSqlServerKeyEscrow(configuration));
		var escrow = provider.GetRequiredService<IKeyEscrowService>();

		_ = await Should.ThrowAsync<ArgumentOutOfRangeException>(
			() => escrow.GenerateRecoveryTokensAsync("key-1", 3, null, null, CancellationToken.None));
		_ = await Should.ThrowAsync<ArgumentOutOfRangeException>(
			() => escrow.GenerateRecoveryTokensAsync("key-1", null, 7, null, CancellationToken.None));
	}

	private static SqlServerKeyEscrowService Create(Action<SqlServerKeyEscrowOptions> configure)
	{
		var options = new SqlServerKeyEscrowOptions { ConnectionString = ConnectionString };
		configure(options);
		return new SqlServerKeyEscrowService(
			Microsoft.Extensions.Options.Options.Create(options),
			A.Fake<IEncryptionProvider>(),
			NullLogger<SqlServerKeyEscrowService>.Instance);
	}

	private static ServiceProvider BuildProvider(Action<IServiceCollection> configure)
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddSingleton(A.Fake<IEncryptionProvider>());
		configure(services);
		return services.BuildServiceProvider();
	}
}
