// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project

using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Jobs;
using BenchmarkDotNet.Running;

namespace Excalibur.Dispatch.Benchmarks;

public class Program
{
	public static void Main(string[] args)
	{
		if (args.Length > 0 && string.Equals(args[0], "envelope-admission-benchmarks", StringComparison.Ordinal))
		{
			// Keep the admission job's explicit generated-build arguments: the global mutator below
			// supplies a different argument list for the pre-existing benchmark configurations.
			_ = BenchmarkSwitcher.FromTypes([typeof(Diagnostics.EnvelopeAdmissionBenchmarks)])
				.Run(args[1..], DefaultConfig.Instance);
			return;
		}

		if (args.Length > 0 && string.Equals(args[0], "envelope-admission-probe", StringComparison.Ordinal))
		{
			Diagnostics.EnvelopeAdmissionProbe.RunAsync(args[1..]).GetAwaiter().GetResult();
			return;
		}

		if (args.Length > 0 && string.Equals(args[0], "handler-invoker-path-verify", StringComparison.Ordinal))
		{
			if (args.Length != 2)
			{
				throw new ArgumentException("Specify exactly one fixture verification mode.", nameof(args));
			}

			Diagnostics.HandlerInvokerPathVerification.RunAsync(args[1]).GetAwaiter().GetResult();
			return;
		}

		if (args.Length > 0 && string.Equals(args[0], "asynclocal-density-probe", StringComparison.Ordinal))
		{
			Diagnostics.AsyncLocalDensityProbe.RunAsync().GetAwaiter().GetResult();
			return;
		}

		// Preserve each declared job while leaving the machine's power plan unchanged.
		var config = DefaultConfig.Instance.AddJob(Job.Default.DontEnforcePowerPlan()
			.WithArguments([new MsBuildArgument("-m:1"), new MsBuildArgument("/p:BuildExamplesAndTests=true")])
			.AsMutator());
		_ = BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args, config);
	}
}
