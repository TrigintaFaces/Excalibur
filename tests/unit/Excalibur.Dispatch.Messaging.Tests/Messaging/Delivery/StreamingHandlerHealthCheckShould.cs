// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Delivery;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Excalibur.Dispatch.Tests.Messaging.Delivery;

/// <summary>
/// Regression lock: the streaming handler health check reports on DECLARED registrations resolved
/// through the service provider, and scans the loaded assemblies only when the consumer opted in.
/// </summary>
/// <remarks>
/// <para>
/// A handler type compiled into a loaded assembly is not a registration. A check that scans for types
/// reports Healthy for a deployment that registered nothing — a reassurance an operator or an
/// orchestrator acts on — and, under trimming, reports a subsystem absent that is in fact wired. Both
/// directions are wrong in the direction nobody notices, which is why the declared source is the default.
/// </para>
/// <para>
/// This test assembly contains a handler type (the fixture below) that is never registered by default,
/// so the ambient scan has something to find. Each safety arm uses that to carry its own control.
/// </para>
/// </remarks>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait("Component", "HealthCheck")]
public sealed class StreamingHandlerHealthCheckShould
{
	/// <summary>
	/// LIVENESS. A registered handler resolves through the service provider and the subsystem reports
	/// Healthy. An implementation that reported Degraded unconditionally would satisfy every safety arm
	/// below and fail this one.
	/// </summary>
	[Fact]
	public async Task ReportHealthy_WhenARegisteredHandlerResolves()
	{
		var services = new ServiceCollection();
		_ = services.AddHealthChecks().AddStreamingHandlerHealthCheck();
		_ = services.AddSingleton<IStreamingDocumentHandler<ProbeDocument, string>, ProbeStreamingHandler>();

		var result = await CheckAsync(services);

		result.Status.ShouldBe(HealthStatus.Healthy);
		((int)result.Data["registered_handler_count"]).ShouldBe(1);
	}

	/// <summary>
	/// SAFETY, with its control inside the arm. A handler type present in a loaded assembly but never
	/// registered must not produce Healthy — and the control proves the ambient scan WOULD have found
	/// that very type, so a check that discovered nothing at all cannot pass this arm.
	/// </summary>
	[Fact]
	public async Task NotReportHealthy_WhenAHandlerTypeIsCompiledInButNotRegistered()
	{
		var services = new ServiceCollection();
		_ = services.AddHealthChecks().AddStreamingHandlerHealthCheck();

		var byDefault = await CheckAsync(services);

		// CONTROL, in the same arm: with the scan opted in, the unregistered fixture type IS found.
		var optedInServices = new ServiceCollection();
		_ = optedInServices.AddHealthChecks().AddStreamingHandlerHealthCheck(allowAssemblyScan: true);

		var optedIn = await CheckAsync(optedInServices);

		((int)optedIn.Data["discovered_handler_count"]).ShouldBeGreaterThan(
			0,
			"control: the opt-in scan must find the unregistered handler type in this assembly, or the assertion below is vacuous");

		byDefault.Status.ShouldBe(
			HealthStatus.Degraded,
			"a compiled-in handler type is not a registration and must not report the subsystem healthy");
		((int)byDefault.Data["registered_handler_count"]).ShouldBe(0);
	}

	/// <summary>
	/// SAFETY. The scan does not run by default, so its result is absent from the reported data. The
	/// control for this arm is the previous one, which proves the key appears when the scan does run.
	/// </summary>
	[Fact]
	public async Task NotScanTheLoadedAssemblies_ByDefault()
	{
		var services = new ServiceCollection();
		_ = services.AddHealthChecks().AddStreamingHandlerHealthCheck();

		var result = await CheckAsync(services);

		result.Data.ShouldNotContainKey(
			"discovered_handler_count",
			"the ambient scan must not run unless the consumer opted into it");
	}

	/// <summary>
	/// A handler registered AFTER the health check is still part of the declared set: the registration
	/// order a consumer uses is not ours to constrain.
	/// </summary>
	[Fact]
	public async Task ReportHealthy_WhenTheHandlerIsRegisteredAfterTheHealthCheck()
	{
		var services = new ServiceCollection();
		_ = services.AddHealthChecks().AddStreamingHandlerHealthCheck();
		_ = services.AddSingleton<IStreamingDocumentHandler<ProbeDocument, string>, ProbeStreamingHandler>();

		var result = await CheckAsync(services);

		result.Status.ShouldBe(HealthStatus.Healthy);
	}

	private static async Task<HealthCheckResult> CheckAsync(IServiceCollection services)
	{
		using var provider = services.BuildServiceProvider();

		var registration = provider
			.GetRequiredService<Microsoft.Extensions.Options.IOptions<HealthCheckServiceOptions>>()
			.Value
			.Registrations
			.Single(static r => r.Name == "streaming-handler");

		var healthCheck = registration.Factory(provider);
		var context = new HealthCheckContext { Registration = registration };

		return await healthCheck.CheckHealthAsync(context, CancellationToken.None);
	}

	/// <summary>A document the probe handler streams over.</summary>
	internal sealed class ProbeDocument : IDispatchDocument
	{
		public string DocumentId { get; } = "probe";
	}

	/// <summary>
	/// A handler implementation that is compiled into this assembly and is NOT registered by default.
	/// Its mere presence is what the ambient scan would find, and is what the declared default must
	/// decline to call healthy.
	/// </summary>
	internal sealed class ProbeStreamingHandler : IStreamingDocumentHandler<ProbeDocument, string>
	{
		public async IAsyncEnumerable<string> HandleAsync(
			ProbeDocument document,
			IMessageContext context,
			[System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
		{
			await Task.CompletedTask.ConfigureAwait(false);
			yield return "probe";
		}
	}
}
