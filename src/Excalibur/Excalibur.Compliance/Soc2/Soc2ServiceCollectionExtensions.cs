// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using System.Diagnostics.CodeAnalysis;

using Excalibur.Compliance;
using Excalibur.Compliance.Soc2;
using Excalibur.Compliance.Soc2.Validators;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Extension methods for registering SOC 2 compliance services.
/// </summary>
public static class Soc2ServiceCollectionExtensions
{
	/// <summary>
	/// Adds SOC 2 compliance services to the service collection.
	/// </summary>
	/// <param name="services">The service collection.</param>
	/// <param name="configureOptions">Optional configuration action.</param>
	/// <returns>The service collection for chaining.</returns>
	public static IServiceCollection AddSoc2Compliance(
		this IServiceCollection services,
		Action<Soc2Options>? configureOptions = null)
	{
		// Configure options
		var optionsBuilder = services.AddOptions<Soc2Options>();
		if (configureOptions != null)
		{
			_ = optionsBuilder.Configure(configureOptions);
		}

		_ = optionsBuilder.ValidateOnStart();

		RegisterSoc2ComplianceCore(services);

		return services;
	}

	/// <summary>
	/// Adds SOC 2 compliance services using an <see cref="IConfiguration"/> section.
	/// </summary>
	/// <param name="services">The service collection.</param>
	/// <param name="configuration">The configuration section to bind to <see cref="Soc2Options"/>.</param>
	/// <returns>The service collection for chaining.</returns>
	public static IServiceCollection AddSoc2Compliance(
		this IServiceCollection services,
		IConfiguration configuration)
	{
		ArgumentNullException.ThrowIfNull(configuration);

		_ = services.AddOptions<Soc2Options>()
			.Bind(configuration)
			.ValidateOnStart();

		RegisterSoc2ComplianceCore(services);

		return services;
	}

	/// <summary>
	/// Adds the in-memory SOC 2 report store for development and testing.
	/// </summary>
	/// <param name="services">The service collection.</param>
	/// <returns>The service collection for chaining.</returns>
	/// <remarks>
	/// The in-memory store is NOT suitable for production use as data is lost
	/// when the application restarts. Use a persistent implementation for production.
	/// </remarks>
	public static IServiceCollection AddInMemorySoc2ReportStore(this IServiceCollection services)
	{
		// The store's constructor REQUIRES both the ambient context and the tenant-context options, so both
		// must resolve. AddDefaultTenantContext registers the single-tenant default context and the
		// TenantContextOptions binding; TryAdd keeps a host's own context, which the multi-tenancy
		// composition replaces with the resolver-driven one.
		_ = services.AddDefaultTenantContext();
		services.TryAddSingleton(sp => new InMemorySoc2ReportStore(
			sp.GetRequiredService<Excalibur.Dispatch.ITenantContext>(),
			sp.GetRequiredService<IOptions<Excalibur.Dispatch.TenantContextOptions>>()));
		services.TryAddSingleton<ISoc2ReportStore>(sp => sp.GetRequiredService<InMemorySoc2ReportStore>());
		return services;
	}

	/// <summary>
	/// Adds a custom SOC 2 report store implementation.
	/// </summary>
	/// <typeparam name="TStore">The store implementation type.</typeparam>
	/// <param name="services">The service collection.</param>
	/// <returns>The service collection for chaining.</returns>
	public static IServiceCollection AddSoc2ReportStore<
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
	TStore>(this IServiceCollection services)
		where TStore : class, ISoc2ReportStore
	{
		_ = services.AddScoped<ISoc2ReportStore, TStore>();
		return services;
	}

	/// <summary>
	/// Adds a control validator to the service collection.
	/// </summary>
	/// <typeparam name="TValidator">The validator type.</typeparam>
	/// <param name="services">The service collection.</param>
	/// <returns>The service collection for chaining.</returns>
	public static IServiceCollection AddControlValidator<
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
	TValidator>(this IServiceCollection services)
		where TValidator : class, IControlValidator
	{
		_ = services.AddSingleton<IControlValidator, TValidator>();
		return services;
	}

	/// <summary>
	/// Adds SOC 2 compliance with all built-in validators.
	/// </summary>
	/// <param name="services">The service collection.</param>
	/// <param name="configureOptions">Optional configuration action.</param>
	/// <returns>The service collection for chaining.</returns>
	public static IServiceCollection AddSoc2ComplianceWithBuiltInValidators(
		this IServiceCollection services,
		Action<Soc2Options>? configureOptions = null)
	{
		_ = services.AddSoc2Compliance(configureOptions);
		RegisterBuiltInValidators(services);
		return services;
	}

	/// <summary>
	/// Adds SOC 2 compliance with all built-in validators using an <see cref="IConfiguration"/> section.
	/// </summary>
	/// <param name="services">The service collection.</param>
	/// <param name="configuration">The configuration section to bind to <see cref="Soc2Options"/>.</param>
	/// <returns>The service collection for chaining.</returns>
	public static IServiceCollection AddSoc2ComplianceWithBuiltInValidators(
		this IServiceCollection services,
		IConfiguration configuration)
	{
		_ = services.AddSoc2Compliance(configuration);
		RegisterBuiltInValidators(services);
		return services;
	}

	/// <summary>
	/// Adds continuous compliance monitoring as a background service.
	/// </summary>
	/// <param name="services">The service collection.</param>
	/// <returns>The service collection for chaining.</returns>
	/// <remarks>
	/// <para>
	/// This enables continuous monitoring that:
	/// </para>
	/// <list type="bullet">
	/// <item><description>Runs control validation on a configurable interval</description></item>
	/// <item><description>Detects compliance gaps and status changes</description></item>
	/// <item><description>Generates alerts for gaps exceeding severity threshold</description></item>
	/// </list>
	/// <para>
	/// If no <see cref="IComplianceAlertHandler"/> is registered, a default logging
	/// handler will be used. Register your own handler(s) for integration with
	/// SIEM, PagerDuty, email, Slack, etc.
	/// </para>
	/// </remarks>
	public static IServiceCollection AddSoc2ContinuousMonitoring(this IServiceCollection services)
	{
		// Add default logging handler if no handler is registered
		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IComplianceAlertHandler, LoggingComplianceAlertHandler>());

		// Add background service
		_ = services.AddHostedService<ComplianceMonitoringService>();

		return services;
	}

	/// <summary>
	/// Adds a custom compliance alert handler.
	/// </summary>
	/// <typeparam name="THandler">The handler implementation type.</typeparam>
	/// <param name="services">The service collection.</param>
	/// <returns>The service collection for chaining.</returns>
	/// <remarks>
	/// Multiple handlers can be registered. All handlers will receive alerts.
	/// </remarks>
	public static IServiceCollection AddComplianceAlertHandler<
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
	THandler>(this IServiceCollection services)
		where THandler : class, IComplianceAlertHandler
	{
		_ = services.AddSingleton<IComplianceAlertHandler, THandler>();
		return services;
	}

	/// <summary>
	/// Adds SOC 2 compliance with built-in validators and continuous monitoring.
	/// </summary>
	/// <param name="services">The service collection.</param>
	/// <param name="configureOptions">Optional configuration action.</param>
	/// <returns>The service collection for chaining.</returns>
	/// <remarks>
	/// This is a convenience method that combines:
	/// <list type="bullet">
	/// <item><description><see cref="AddSoc2ComplianceWithBuiltInValidators(IServiceCollection, Action{Soc2Options}?)"/></description></item>
	/// <item><description><see cref="AddSoc2ContinuousMonitoring"/></description></item>
	/// </list>
	/// </remarks>
	public static IServiceCollection AddSoc2ComplianceWithMonitoring(
		this IServiceCollection services,
		Action<Soc2Options>? configureOptions = null)
	{
		_ = services.AddSoc2ComplianceWithBuiltInValidators(configureOptions);
		_ = services.AddSoc2ContinuousMonitoring();
		return services;
	}

	/// <summary>
	/// Adds SOC 2 compliance with built-in validators and continuous monitoring
	/// using an <see cref="IConfiguration"/> section.
	/// </summary>
	/// <param name="services">The service collection.</param>
	/// <param name="configuration">The configuration section to bind to <see cref="Soc2Options"/>.</param>
	/// <returns>The service collection for chaining.</returns>
	public static IServiceCollection AddSoc2ComplianceWithMonitoring(
		this IServiceCollection services,
		IConfiguration configuration)
	{
		_ = services.AddSoc2ComplianceWithBuiltInValidators(configuration);
		_ = services.AddSoc2ContinuousMonitoring();
		return services;
	}

	private static void RegisterSoc2ComplianceCore(IServiceCollection services)
	{
		// Register validator
		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IValidateOptions<Soc2Options>, Soc2OptionsValidator>());

		// A category enabled here that no registered validator can assess is reported honestly in the
		// finished attestation and nowhere the person configuring it will look. This says it at the
		// configuration site instead — as a startup warning, never a refusal: validators are opt-in, so
		// zero coverage is a legitimate state the report states honestly, and whether one is registered
		// is a property of the service graph rather than of the options value.
		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IHostedService, Soc2CoverageStartupDiagnostic>());

		// Register core services
		services.TryAddScoped<ISoc2ComplianceService, Soc2ComplianceService>();
		services.TryAddScoped<IControlValidationService, ControlValidationService>();

		// Register report generation services
		services.TryAddScoped<ISoc2ReportGenerator, Soc2ReportGenerator>();

		// Register export services
		services.TryAddScoped<ISoc2ReportExporter, Soc2ReportExporter>();
	}

	private static void RegisterBuiltInValidators(IServiceCollection services)
	{
		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IControlValidator, EncryptionControlValidator>());
		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IControlValidator, AuditLogControlValidator>());
		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IControlValidator, AvailabilityControlValidator>());
		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IControlValidator, ProcessingIntegrityControlValidator>());
		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IControlValidator, ConfidentialityControlValidator>());
	}
}
