// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using System.Diagnostics.CodeAnalysis;

using Excalibur.Dispatch.Hosting.AwsLambda;

using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Extension methods for configuring AWS Lambda serverless hosting services.
/// </summary>
public static class AwsLambdaServiceCollectionExtensions
{
	/// <summary>
	/// Adds AWS Lambda serverless hosting services to the specified service collection.
	/// </summary>
	/// <param name="services"> The service collection to add services to. </param>
	/// <returns> The service collection for chaining. </returns>
	/// <exception cref="ArgumentNullException"> Thrown when services is null. </exception>
	/// <remarks>
	/// <para>
	/// No Lambda JSON serializer is registered. The Lambda runtime takes its serializer from the function's
	/// <c>LambdaSerializer</c> attribute or from <c>LambdaBootstrapBuilder</c>, never from this container; use
	/// <c>SourceGeneratorLambdaJsonSerializer&lt;TContext&gt;</c> there so the function runs under Native AOT.
	/// </para>
	/// <para>
	/// A container built without a host never starts hosted services, so call
	/// <c>ValidateStartupGates()</c> on the built provider to run the framework's fail-fast startup checks.
	/// </para>
	/// </remarks>
	public static IServiceCollection AddAwsLambdaServerless(this IServiceCollection services)
	{
		ArgumentNullException.ThrowIfNull(services);

		_ = services.AddValidatedServerlessHostOptions();

		// Register AWS Lambda specific services
		services.TryAddSingleton<IServerlessHostProvider, AwsLambdaHostProvider>();
		services.TryAddSingleton<IColdStartOptimizer, AwsLambdaColdStartOptimizer>();

		// the "running on AWS Lambda?" decision is configuration: default the cold-start flag ONCE
		// at the composition root from the AWS_LAMBDA_FUNCTION_NAME environment variable (AWS sets it on
		// every invocation). The optimizer injects IOptions<AwsLambdaOptions> and reads the flag; tests set
		// it directly, with no environment-variable mocking.
		_ = services.Configure<AwsLambdaOptions>(o =>
			o.ColdStartOptimizationEnabled = !string.IsNullOrEmpty(
				Environment.GetEnvironmentVariable("AWS_LAMBDA_FUNCTION_NAME")));

		return services;
	}

	/// <summary>
	/// Adds AWS Lambda serverless hosting services to the specified service collection with configuration.
	/// </summary>
	/// <param name="services"> The service collection to add services to. </param>
	/// <param name="configureOptions"> An action to configure the serverless host options. </param>
	/// <returns> The service collection for chaining. </returns>
	/// <exception cref="ArgumentNullException"> Thrown when services or configureOptions is null. </exception>
	public static IServiceCollection AddAwsLambdaServerless(
		this IServiceCollection services,
		Action<ServerlessHostOptions> configureOptions)
	{
		ArgumentNullException.ThrowIfNull(services);
		ArgumentNullException.ThrowIfNull(configureOptions);

		_ = services.AddAwsLambdaServerless();
		_ = services.AddOptions<ServerlessHostOptions>()
			.Configure(configureOptions)
			.ValidateOnStart();

		return services;
	}

	/// <summary>
	/// Adds AWS Lambda serverless hosting services to the specified service collection
	/// using an <see cref="IConfiguration"/> section.
	/// </summary>
	/// <param name="services"> The service collection to add services to. </param>
	/// <param name="configuration"> The configuration section to bind serverless host options from. </param>
	/// <returns> The service collection for chaining. </returns>
	/// <exception cref="ArgumentNullException"> Thrown when services or configuration is null. </exception>
	[RequiresUnreferencedCode("IConfiguration binding uses reflection. AOT consumers should use the Action<ServerlessHostOptions> overload instead.")]
	[RequiresDynamicCode("Configuration binding and options validation use reflection, which requires runtime code generation. Use source-generated registration when targeting Native AOT.")]
	[UnconditionalSuppressMessage("AOT", "IL3050:RequiresDynamicCode",
		Justification = "AOT-safe: IConfiguration.Bind() requires dynamic code -- see Action<T> overload as AOT alternative")]
	public static IServiceCollection AddAwsLambdaServerless(
		this IServiceCollection services,
		IConfiguration configuration)
	{
		ArgumentNullException.ThrowIfNull(services);
		ArgumentNullException.ThrowIfNull(configuration);

		_ = services.AddAwsLambdaServerless();
		_ = services.AddOptions<ServerlessHostOptions>()
			.Bind(configuration)
			.ValidateOnStart();

		return services;
	}
}
