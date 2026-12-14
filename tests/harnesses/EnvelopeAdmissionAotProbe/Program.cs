// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Runtime.CompilerServices;
using System.Text.Json;

using Excalibur.Dispatch.Delivery.Registry;

namespace EnvelopeAdmissionAotProbe;

internal static class Program
{
	public static async Task<int> Main()
	{
		if (RuntimeFeature.IsDynamicCodeSupported || JsonSerializer.IsReflectionEnabledByDefault)
		{
			Console.Error.WriteLine("Run the published native executable with reflection-based JSON disabled.");
			return 2;
		}

		MessageTypeRegistry.RegisterType<AcceptedNotice>();
		MessageTypeRegistry.RegisterType<UnhandledNotice>();
		MessageTypeRegistry.RegisterType<MissingPlanNotice>();
		MessageTypeRegistry.RegisterType<LateNotice>();
		MessageTypeRegistry.RegisterType<BaseNotice>();
		MessageTypeRegistry.RegisterType<DerivedNotice>();
		var checks = new ProbeChecks();
		var failures = new List<string>();
		foreach (var scenario in ProbeCases.Scenarios())
		{
			await RunAsync(scenario.Name, () => ProbeCases.RunAsync(scenario, checks), failures);
		}

		await RunAsync("default inbox duplicate", () => ProbeCases.DuplicateAsync(checks), failures);
		await RunAsync("direct receiver restores", () => ProbeCases.DirectReceiverAsync(checks), failures);
		await RunAsync("late handler registration replaces cached absence", () => ProbeCases.LateRegistrationAsync(checks), failures);
		await RunAsync("single-concurrency preparation, FIFO and shutdown drain", () => ProbeScheduling.RunAsync(checks), failures);
		Console.WriteLine($"{(failures.Count == 0 ? "PASS" : "FAIL")}: {checks.Count} native envelope admission checks; {failures.Count} failed cases");
		return failures.Count == 0 ? 0 : 1;
	}

	private static async Task RunAsync(string name, Func<Task> run, List<string> failures)
	{
		try
		{
			await run();
			Console.WriteLine("ok: " + name);
		}
		catch (Exception exception)
		{
			var failure = $"{name}: {exception.GetType().FullName}: {exception.Message}";
			failures.Add(failure);
			Console.Error.WriteLine("NOT OK: " + failure);
		}
	}
}

internal sealed class ProbeChecks
{
	internal int Count { get; private set; }

	internal void Require(bool condition, string assertion)
	{
		if (!condition)
		{
			throw new InvalidOperationException(assertion);
		}

		Count++;
	}
}
