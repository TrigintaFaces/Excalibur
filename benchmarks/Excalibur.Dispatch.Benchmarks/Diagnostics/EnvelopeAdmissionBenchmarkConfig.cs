// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Jobs;

namespace Excalibur.Dispatch.Benchmarks.Diagnostics;

/// <summary>Out-of-process macro measurements; cold receives use the separate one-shot probe.</summary>
internal sealed class EnvelopeAdmissionBenchmarkConfig : ManualConfig
{
	public EnvelopeAdmissionBenchmarkConfig()
	{
		AddJob(Job.Default
			.WithId("envelope-admission-warm")
			.WithLaunchCount(1)
			.WithWarmupCount(3)
			.WithIterationCount(8)
			.WithInvocationCount(1)
			.WithUnrollFactor(1)
			.WithArguments(
			[
				new MsBuildArgument("-m:1"),
				new MsBuildArgument("/p:BuildExamplesAndTests=true"),
				new MsBuildArgument("/p:UsePackageReferences=false"),
				new MsBuildArgument("/p:UseSharedCompilation=false"),
				new MsBuildArgument("/nodeReuse:false"),
			])
			.WithEnvironmentVariable(EnvelopeAdmissionProbe.ExpectationVariable,
				EnvelopeAdmissionProbe.ExpectedBehavior.ToString())
			.DontEnforcePowerPlan());
	}
}
