// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Compliance;
using Excalibur.Compliance.Soc2;
using Excalibur.Compliance.Soc2.Validators;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Excalibur.Compliance.Tests.Soc2;

[Trait("Category", "Unit")]
[Trait("Component", "Compliance")]
[Trait("Pattern", "Contract")]
public sealed class Soc2ServiceCollectionExtensionsShould
{
    [Fact]
    public async Task ResolveBothScopedServicesAndReportUnassessedControlsHonestly()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSoc2Compliance();
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
        await using var scope = provider.CreateAsyncScope();
        var controls = scope.ServiceProvider.GetRequiredService<IControlValidationService>();
        var compliance = scope.ServiceProvider.GetRequiredService<ISoc2ComplianceService>();
        var result = await controls.ValidateControlAsync("unregistered-control", CancellationToken.None);
        result.ControlId.ShouldBe("unregistered-control");
        result.IsConfigured.ShouldBeFalse();
        result.EffectivenessScore.ShouldBe(ControlEffectiveness.Unverified);
        var status = await compliance.GetComplianceStatusAsync("consumer-tenant", CancellationToken.None);
        status.TenantId.ShouldBe("consumer-tenant");
        status.OverallLevel.ShouldBe(ComplianceLevel.Unknown);
        scope.ServiceProvider.GetRequiredService<IControlValidationService>().ShouldBeSameAs(controls);
        scope.ServiceProvider.GetRequiredService<ISoc2ComplianceService>().ShouldBeSameAs(compliance);
        await using var other = provider.CreateAsyncScope();
        other.ServiceProvider.GetRequiredService<IControlValidationService>().ShouldNotBeSameAs(controls);
        other.ServiceProvider.GetRequiredService<ISoc2ComplianceService>().ShouldNotBeSameAs(compliance);
    }

	[Fact]
	public void RegisterSoc2ComplianceServices()
	{
		// Arrange
		var services = new ServiceCollection();

		// Act
		services.AddSoc2Compliance();

		// Assert
		services.Any(d => d.ServiceType == typeof(ISoc2ComplianceService)).ShouldBeTrue();
		services.Any(d => d.ServiceType == typeof(IControlValidationService)).ShouldBeTrue();
		services.Any(d => d.ServiceType == typeof(ISoc2ReportGenerator)).ShouldBeTrue();
		services.Any(d => d.ServiceType == typeof(ISoc2ReportExporter)).ShouldBeTrue();
	}

	[Fact]
	public void RegisterSoc2ComplianceWithOptions()
	{
		// Arrange
		var services = new ServiceCollection();

		// Act
		services.AddSoc2Compliance(opts => opts.Monitoring.EnableContinuousMonitoring = false);

		// Assert
		services.Any(d => d.ServiceType == typeof(ISoc2ComplianceService)).ShouldBeTrue();
	}

	[Fact]
	public void RegisterInMemorySoc2ReportStore()
	{
		// Arrange
		var services = new ServiceCollection();

		// Act
		services.AddInMemorySoc2ReportStore();

		// Assert
		var provider = services.BuildServiceProvider();
		provider.GetService<ISoc2ReportStore>().ShouldNotBeNull();
	}

	[Fact]
	public void RegisterCustomReportStore()
	{
		// Arrange
		var services = new ServiceCollection();

		// Act
		services.AddSoc2ReportStore<InMemorySoc2ReportStore>();

		// Assert
		var descriptor = services.FirstOrDefault(d => d.ServiceType == typeof(ISoc2ReportStore));
		descriptor.ShouldNotBeNull();
		descriptor.ImplementationType.ShouldBe(typeof(InMemorySoc2ReportStore));
	}

	[Fact]
	public void RegisterControlValidator()
	{
		// Arrange
		var services = new ServiceCollection();

		// Act
		services.AddControlValidator<EncryptionControlValidator>();

		// Assert
		var descriptor = services.FirstOrDefault(d =>
			d.ServiceType == typeof(IControlValidator) &&
			d.ImplementationType == typeof(EncryptionControlValidator));
		descriptor.ShouldNotBeNull();
	}

	[Fact]
	public void RegisterSoc2ComplianceWithBuiltInValidators()
	{
		// Arrange
		var services = new ServiceCollection();

		// Act
		services.AddSoc2ComplianceWithBuiltInValidators();

		// Assert
		var validatorDescriptors = services.Where(d => d.ServiceType == typeof(IControlValidator)).ToList();
		validatorDescriptors.Count.ShouldBeGreaterThanOrEqualTo(5);
	}

	[Fact]
	public void RegisterTheBuiltInValidatorsOnceWhenTheBundleIsAddedTwice()
	{
		// Arrange -- a consumer reaches this by calling a built-ins overload and a monitoring
		// overload, each of which registers the bundle.
		var services = new ServiceCollection();

		// Act
		services.AddSoc2ComplianceWithBuiltInValidators();
		services.AddSoc2ComplianceWithBuiltInValidators();

		// Assert -- a duplicated validator duplicates every control it supports, and both
		// aggregation sites average over that list, so a duplicate is double-weighted in a
		// verdict reported to an auditor.
		var validatorDescriptors = services.Where(d => d.ServiceType == typeof(IControlValidator)).ToList();
		validatorDescriptors.Count.ShouldBe(5);
		validatorDescriptors.Select(d => d.ImplementationType).Distinct().Count().ShouldBe(5);
	}

	[Fact]
	public void RegisterSoc2ContinuousMonitoring()
	{
		// Arrange
		var services = new ServiceCollection();

		// Act
		services.AddSoc2ContinuousMonitoring();

		// Assert
		services.Any(d => d.ServiceType == typeof(IComplianceAlertHandler)).ShouldBeTrue();
		services.Any(d => d.ServiceType == typeof(IHostedService)).ShouldBeTrue();
	}

	[Fact]
	public void RegisterCustomAlertHandler()
	{
		// Arrange
		var services = new ServiceCollection();

		// Act
		services.AddComplianceAlertHandler<LoggingComplianceAlertHandler>();

		// Assert
		var descriptor = services.FirstOrDefault(d =>
			d.ServiceType == typeof(IComplianceAlertHandler) &&
			d.ImplementationType == typeof(LoggingComplianceAlertHandler));
		descriptor.ShouldNotBeNull();
	}

	[Fact]
	public void RegisterSoc2ComplianceWithMonitoring()
	{
		// Arrange
		var services = new ServiceCollection();

		// Act
		services.AddSoc2ComplianceWithMonitoring();

		// Assert
		services.Any(d => d.ServiceType == typeof(ISoc2ComplianceService)).ShouldBeTrue();
		services.Any(d => d.ServiceType == typeof(IControlValidator)).ShouldBeTrue();
		services.Any(d => d.ServiceType == typeof(IHostedService)).ShouldBeTrue();
		services.Any(d => d.ServiceType == typeof(IComplianceAlertHandler)).ShouldBeTrue();
	}
}
