// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;
using System.Reflection;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Configuration;
using Excalibur.Hosting.Builders;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Hosting.Tests.Builders;

/// <summary>
/// Locks the Excalibur-to-Dispatch bridge so that the composition which reflects over nothing carries no
/// trimming or ahead-of-time annotation, while the one that scans an assembly carries both.
/// </summary>
/// <remarks>
/// <para>
/// There was one method, with an optional configure parameter, and its body null-coalesced to the
/// entry-assembly scan. The scan is a real hazard, so the method was annotated -- and because the
/// annotation is on the METHOD, it fired for every caller, including one who supplied a configure action
/// and registered handlers with the source generator. The AOT-safe composition therefore could not be
/// made warning-clean at all, and the diagnostic's own advice ("use the source-generated handler
/// registration") did not silence it.
/// </para>
/// <para>
/// That matters more here than a spurious warning usually would. A false positive on an AOT analyzer
/// trains consumers to suppress it, and a suppressed analyzer cannot report the real violations
/// afterwards -- so the annotation was costing us the instrument that defends trimming and Native AOT,
/// and costing it on the consumer who did everything right. The remedy is the first-party one: split the
/// overload, as System.Text.Json annotates its reflection-based overloads and leaves the
/// source-generated ones clean.
/// </para>
/// <para>
/// These arms are the always-run form. The guarantee is also exercised at the tier that actually
/// matters, a real Native AOT publish, by tests/harnesses/AotDefaultsProbe -- which publishes with
/// ILLinkTreatWarningsAsErrors, so re-annotating the configure overload fails that publish. These arms
/// exist because that probe is not run by every test pass.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
public sealed class DispatchBridgeRegistrationIsTrimSafeShould
{
	private static MethodInfo ConfigureOverload() =>
		BridgeOverloads().Single(static m => m.GetParameters().Length == 2);

	private static MethodInfo ScanningOverload() =>
		BridgeOverloads().Single(static m => m.GetParameters().Length == 1);

	private static MethodInfo[] BridgeOverloads() =>
		[.. typeof(ExcaliburBuilderDispatchExtensions)
			.GetMethods(BindingFlags.Public | BindingFlags.Static)
			.Where(static m => m.Name == "AddDispatch")];

	// --- Safety: the composition that reflects over nothing is publishable warning-clean ---

	[Fact]
	public void CarryNoAotAnnotationOnTheConfigureOverload()
	{
		var method = ConfigureOverload();

		method.GetCustomAttribute<RequiresUnreferencedCodeAttribute>().ShouldBeNull(
			"a consumer who names their handlers reflects over nothing, so this call must not report a "
			+ "trimming hazard; an annotation here cannot be narrowed by any runtime condition because the "
			+ "analyzer reads the method, not the argument");
		method.GetCustomAttribute<RequiresDynamicCodeAttribute>().ShouldBeNull(
			"same, for ahead-of-time compilation");
	}

	[Fact]
	public void RequireTheConfigureActionRatherThanDefaultingItToTheScan()
	{
		// This is the structural half, and it is what makes the arm above impossible to satisfy
		// dishonestly. While the parameter was optional, the method had to cover the scan its own default
		// performed, so the only correct annotation was the one that fired for everybody. A nullable or
		// defaulted parameter re-added here puts the scan back inside the unannotated method.
		var parameter = ConfigureOverload().GetParameters()[1];

		parameter.ParameterType.ShouldBe(typeof(Action<IDispatchBuilder>));
		parameter.HasDefaultValue.ShouldBeFalse(
			"an optional configure means this overload can be called with none, which is the scan");
		parameter.IsOptional.ShouldBeFalse();
	}

	// --- Liveness: the scan is still reachable, and still declares what it does ---

	[Fact]
	public void KeepBothAotAnnotationsOnTheScanningOverload()
	{
		// Without this arm, deleting the annotations everywhere would satisfy the safety arms while
		// making the framework silently dishonest about the one path that genuinely is reflective.
		var method = ScanningOverload();

		_ = method.GetCustomAttribute<RequiresUnreferencedCodeAttribute>().ShouldNotBeNull(
			"scanning the entry assembly is a real trimming hazard and must say so");
		_ = method.GetCustomAttribute<RequiresDynamicCodeAttribute>().ShouldNotBeNull(
			"scanning the entry assembly is a real ahead-of-time hazard and must say so");
	}

	[Fact]
	public void RegisterDispatchThroughTheConfigureOverload()
	{
		// Liveness for the split itself: the unannotated overload must actually register the pipeline,
		// or the arms above would pass over a method that does nothing.
		var services = new ServiceCollection();
		_ = services.AddLogging();

		_ = services.AddExcalibur(static x => x.AddDispatch(static _ => { }));

		using var provider = services.BuildServiceProvider();

		_ = provider.GetRequiredService<IDispatcher>().ShouldNotBeNull();
	}

	[Fact]
	public void RefuseANullConfigureRatherThanSilentlyScanning()
	{
		// The old shape accepted null and scanned. Anyone still passing null must be told, not given a
		// reflective composition they did not ask for and cannot publish.
		var services = new ServiceCollection();

		_ = Should.Throw<ArgumentNullException>(() =>
			services.AddExcalibur(static x => x.AddDispatch(configure: null!)));
	}
}
