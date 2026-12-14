// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

using Excalibur.Dispatch.Transport;

namespace Excalibur.Dispatch.Benchmarks.Diagnostics;

/// <summary>
/// Verifies fixture work independently of timing and measures a first managed receive in a fresh process.
/// The cold window excludes process launch and fixture startup; those are not BDN warm measurements.
/// </summary>
internal static class EnvelopeAdmissionProbe
{
	internal const string ExpectationVariable = "DISPATCH_ADMISSION_EXPECTATION";
	private const string ReceiptDirectoryVariable = "DISPATCH_ADMISSION_RECEIPT_DIR";
	private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };

	internal static EnvelopeAdmissionExpectation ExpectedBehavior => ParseExpectation(
		Environment.GetEnvironmentVariable(ExpectationVariable) ?? "baseline");

	public static async Task RunAsync(string[] args)
	{
		if (args.Length < 2)
		{
			throw new ArgumentException("Use verify|cold-matrix baseline|admission <output-directory>, or cold-case baseline|admission <case-index> <trial>.");
		}
		var expectation = ParseExpectation(args[1]);
		switch (args[0])
		{
			case "verify" when args.Length == 3:
				await VerifyAsync(expectation, args[2]).ConfigureAwait(false);
				break;
			case "cold-matrix" when args.Length == 3:
				await ColdMatrixAsync(expectation, args[2]).ConfigureAwait(false);
				break;
			case "cold-case" when args.Length == 4:
				var index = int.Parse(args[2], CultureInfo.InvariantCulture);
				var trial = int.Parse(args[3], CultureInfo.InvariantCulture);
				var receipt = await ColdCaseAsync(EnvelopeAdmissionCase.PrimaryCases().ElementAt(index), expectation, trial).ConfigureAwait(false);
				Console.WriteLine(JsonSerializer.Serialize(receipt, JsonOptions));
				break;
			default:
				throw new ArgumentException("Invalid envelope-admission-probe arguments.");
		}
	}

	internal static void WriteWarmReceipt(EnvelopeAdmissionMeasurement measurement)
	{
		var directory = Environment.GetEnvironmentVariable(ReceiptDirectoryVariable)
			?? Path.Combine(Environment.CurrentDirectory, "BenchmarkDotNet.Artifacts", "envelope-admission-receipts");
		_ = Directory.CreateDirectory(directory);
		var path = Path.Combine(directory, $"warm-{measurement.Expectation}-{measurement.Case}-{Environment.ProcessId}.jsonl");
		// IterationCleanup is outside both the timed workload and MemoryDiagnoser's extra workload.
		File.AppendAllText(path, JsonSerializer.Serialize(measurement, JsonOptions) + Environment.NewLine);
	}

	private static async Task VerifyAsync(EnvelopeAdmissionExpectation expectation, string directory)
	{
		_ = Directory.CreateDirectory(directory);
		var measurements = new List<object>();
		foreach (var @case in EnvelopeAdmissionCase.AllCases())
		{
			await using var fixture = await EnvelopeAdmissionFixture.CreateAsync(@case,
				EnvelopeAdmissionBenchmarks.BatchSize, warm: true, expectation).ConfigureAwait(false);
			await fixture.RunAsync().ConfigureAwait(false);
			measurements.Add(fixture.Verify("MatrixCounters"));
		}

		var accepted = new EnvelopeAdmissionCase(EnvelopeAdmissionProfile.Bare, EnvelopeAdmissionScenario.Accepted, 256);
		var unhandled = accepted with { Scenario = EnvelopeAdmissionScenario.UnhandledEvent };
		await ControlAsync("ProtectedAccepted", accepted).ConfigureAwait(false);
		await ControlAsync("UnhandledAckPolicy", unhandled, acknowledgeUnhandled: true).ConfigureAwait(false);
		await ControlAsync("MalformedUnhandledPolicy", unhandled, acknowledgeUnhandled: true, malformed: true).ConfigureAwait(false);
		await ControlAsync("InvalidType", accepted with { Scenario = EnvelopeAdmissionScenario.InvalidType }).ConfigureAwait(false);
		await ControlAsync("WrongTenant", accepted with { Scenario = EnvelopeAdmissionScenario.WrongTenant }).ConfigureAwait(false);
		await ControlAsync("UnknownOuterRestores", unhandled, unknownOuter: true).ConfigureAwait(false);
		await ControlAsync("DefaultInboxDuplicate", accepted with { Profile = EnvelopeAdmissionProfile.InboxDefault }, duplicates: true).ConfigureAwait(false);
		await ControlAsync("StoreBackedInboxDuplicate", accepted with { Profile = EnvelopeAdmissionProfile.InboxDefault }, storeBacked: true, duplicates: true).ConfigureAwait(false);
		await ControlAsync("RoutingUnhandledContinues", unhandled with { Profile = EnvelopeAdmissionProfile.LocalRouting }).ConfigureAwait(false);
		await using (var direct = await EnvelopeAdmissionFixture.CreateAsync(accepted, 1, warm: false,
			expectation, directReceive: true).ConfigureAwait(false))
		{
			measurements.Add(new { Name = "DirectReceiverRestores", Counts = await direct.VerifyDirectReceiveAsync().ConfigureAwait(false) });
		}
		measurements.AddRange(await EnvelopeAdmissionFixture.VerifyIntegrityControlsAsync(expectation).ConfigureAwait(false));

		var path = Path.Combine(directory, "fixture-verification.json");
		await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new
		{
			Expectation = expectation.ToString(),
			Environment = CaptureEnvironment(),
			Measurements = measurements,
		}, JsonOptions)).ConfigureAwait(false);
		Console.WriteLine($"Verified 26 matrix cells and 13 controls: {Path.GetFullPath(path)}");

		async Task ControlAsync(string name, EnvelopeAdmissionCase @case, bool acknowledgeUnhandled = false,
			bool malformed = false, bool unknownOuter = false, bool duplicates = false, bool storeBacked = false)
		{
			await using var fixture = await EnvelopeAdmissionFixture.CreateAsync(@case, duplicates ? 2 : 1,
				warm: false, expectation, storeBacked, acknowledgeUnhandled, malformed, unknownOuter, duplicates).ConfigureAwait(false);
			await fixture.RunAsync().ConfigureAwait(false);
			measurements.Add(fixture.Verify(name));
		}
	}

	private static async Task<EnvelopeAdmissionColdReceipt> ColdCaseAsync(EnvelopeAdmissionCase @case,
		EnvelopeAdmissionExpectation expectation, int trial)
	{
		var startup = Stopwatch.GetTimestamp();
		await using var fixture = await EnvelopeAdmissionFixture.CreateAsync(@case, 1, warm: false, expectation).ConfigureAwait(false);
		var startupMilliseconds = Stopwatch.GetElapsedTime(startup).TotalMilliseconds;
		// Process-wide allocation accounting includes awaits on other threads. Keep all other traffic idle.
		var before = GC.GetTotalAllocatedBytes(precise: true);
		await fixture.RunAsync().ConfigureAwait(false);
		var allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
		return new(trial, startupMilliseconds, allocated, fixture.Verify("cold-first-receive"), CaptureEnvironment());
	}

	private static async Task ColdMatrixAsync(EnvelopeAdmissionExpectation expectation, string directory)
	{
		_ = Directory.CreateDirectory(directory);
		var cases = EnvelopeAdmissionCase.PrimaryCases().ToArray();
		var receipts = new List<EnvelopeAdmissionColdReceipt>(cases.Length * 3);
		for (var index = 0; index < cases.Length; index++)
		for (var trial = 1; trial <= 3; trial++)
		{
			var processPath = Environment.ProcessPath ?? throw new InvalidOperationException("The executable path is unavailable.");
			var start = new ProcessStartInfo(processPath)
			{
				UseShellExecute = false,
				CreateNoWindow = true,
				RedirectStandardOutput = true,
				RedirectStandardError = true,
			};
			if (string.Equals(Path.GetFileNameWithoutExtension(processPath), "dotnet", StringComparison.OrdinalIgnoreCase))
			{
				start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
			}
			foreach (var argument in new[]
			{
				"envelope-admission-probe", "cold-case", expectation.ToString(),
				index.ToString(CultureInfo.InvariantCulture), trial.ToString(CultureInfo.InvariantCulture),
			})
			{
				start.ArgumentList.Add(argument);
			}

			using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the cold probe.");
			var outputTask = process.StandardOutput.ReadToEndAsync();
			var errorTask = process.StandardError.ReadToEndAsync();
			using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
			try
			{
				await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
			}
			catch
			{
				if (!process.HasExited)
				{
					process.Kill(entireProcessTree: true);
				}
				throw;
			}
			var output = await outputTask.ConfigureAwait(false);
			var error = await errorTask.ConfigureAwait(false);
			if (process.ExitCode != 0)
			{
				throw new InvalidOperationException($"Cold probe {cases[index]} trial {trial} failed ({process.ExitCode}): {error}\n{output}");
			}
			var receipt = JsonSerializer.Deserialize<EnvelopeAdmissionColdReceipt>(output, JsonOptions)
				?? throw new InvalidOperationException("The child returned no cold receipt.");
			receipts.Add(receipt);
			await File.WriteAllTextAsync(Path.Combine(directory, $"cold-{index:D2}-{trial}.json"), output).ConfigureAwait(false);
		}
		await File.WriteAllTextAsync(Path.Combine(directory, "cold-matrix.json"),
			JsonSerializer.Serialize(receipts, JsonOptions)).ConfigureAwait(false);
		Console.WriteLine($"Recorded {receipts.Count} fresh-process first receives in {Path.GetFullPath(directory)}");
	}

	private static EnvelopeAdmissionEnvironment CaptureEnvironment() => new(
		RuntimeInformation.FrameworkDescription, Environment.Version.ToString(), RuntimeInformation.OSDescription,
		RuntimeInformation.ProcessArchitecture.ToString(), Environment.ProcessId,
		Hash(Assembly.GetExecutingAssembly()), Hash(typeof(Excalibur.Dispatch.Delivery.Dispatcher).Assembly), Hash(typeof(ITransportReceiver).Assembly));

	private static string Hash(Assembly assembly)
	{
		using var stream = File.OpenRead(assembly.Location);
		return Convert.ToHexString(SHA256.HashData(stream));
	}

	private static EnvelopeAdmissionExpectation ParseExpectation(string value) =>
		Enum.TryParse<EnvelopeAdmissionExpectation>(value, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed)
			? parsed : throw new ArgumentException($"Unknown admission expectation '{value}'.");
}
