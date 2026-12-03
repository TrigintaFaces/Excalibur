// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Cdc.SqlServer;

using Microsoft.Extensions.Options;

namespace Excalibur.Cdc.Tests.Builders;

/// <summary>
/// A consumer's <c>Configure&lt;CdcRecoveryOptions&gt;</c> must reach the options the CDC processor
/// actually uses.
/// </summary>
/// <remarks>
/// <para>
/// The registration already routes recovery options through the options pipeline, and its own comment
/// states the reason: "so a consumer's Configure&lt;CdcRecoveryOptions&gt; is honored and the validator
/// below actually runs. Options.Create() bakes a fixed instance that bypasses both." The pipeline was
/// registered and then not consumed — <c>IDatabaseOptions</c> was built from
/// <c>CdcRecoveryOptions.FromCdcOptions(cdcOptions)</c>, so the consumer's delegate was validated at
/// startup and then discarded. Two configuration surfaces, and the consumer's lost silently.
/// </para>
/// <para>
/// Both arms matter. The first proves the consumer's value arrives; the second proves the values derived
/// from <c>CdcOptions</c> still arrive when the consumer configures nothing — without it, resolving from
/// the pipeline would satisfy the first arm while discarding every derived default, which is the same
/// defect pointing the other way.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
public sealed class CdcRecoveryOptionsConfigureShould : UnitTestBase
{
	[Fact]
	public void Honour_a_consumer_Configure_delegate()
	{
		var services = new ServiceCollection();
		_ = services.AddCdcProcessor(cdc => cdc
			.UseSqlServer(sql => sql
				.ConnectionString("Server=localhost;Database=Test;Encrypt=false")
				.DatabaseName("Test")));

		// Registered AFTER AddCdcProcessor, which is the ordering a consumer gets by following the docs.
		_ = services.Configure<CdcRecoveryOptions>(o =>
		{
			o.MaxRecoveryAttempts = 99;
			o.RecoveryAttemptDelay = TimeSpan.FromSeconds(42);
		});

		using var provider = services.BuildServiceProvider();
		var recovery = provider.GetRequiredService<IDatabaseOptions>().RecoveryOptions;

		_ = recovery.ShouldNotBeNull("the SQL Server CDC registration must supply recovery options");
		recovery.MaxRecoveryAttempts.ShouldBe(
			99,
			"a consumer's Configure<CdcRecoveryOptions> is validated at startup, so discarding it afterwards "
			+ "means the value was checked and then ignored");
		recovery.RecoveryAttemptDelay.ShouldBe(TimeSpan.FromSeconds(42));
	}

	[Fact]
	public void Still_derive_from_CdcOptions_when_the_consumer_configures_nothing()
	{
		// The LIVENESS half: reading from the pipeline must not drop the values bridged from CdcOptions.
		var services = new ServiceCollection();
		_ = services.AddCdcProcessor(cdc => cdc
			.UseSqlServer(sql => sql
				.ConnectionString("Server=localhost;Database=Test;Encrypt=false")
				.DatabaseName("Test")));

		_ = services.Configure<CdcOptions>(o => o.MaxRecoveryAttempts = 7);

		using var provider = services.BuildServiceProvider();
		var recovery = provider.GetRequiredService<IDatabaseOptions>().RecoveryOptions;

		_ = recovery.ShouldNotBeNull();
		recovery.MaxRecoveryAttempts.ShouldBe(
			7,
			"CdcOptions remains the bridge for consumers who never touch CdcRecoveryOptions; seeding the "
			+ "pipeline from it is what keeps that true");
	}
}
