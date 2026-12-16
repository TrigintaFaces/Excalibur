// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using BenchmarkDotNet.Attributes;

namespace Excalibur.Dispatch.Benchmarks.Diagnostics;

/// <summary>
/// Measures a bounded real-pump batch, including its final drain, per received message.
/// Corpus allocation and provider construction/priming are excluded. These are aggregate costs, not percentiles.
/// </summary>
[MemoryDiagnoser]
[Config(typeof(EnvelopeAdmissionBenchmarkConfig))]
public class EnvelopeAdmissionBenchmarks
{
	public const int BatchSize = 256;
	private EnvelopeAdmissionFixture? _fixture;

	public static IEnumerable<EnvelopeAdmissionCase> Cases => EnvelopeAdmissionCase.AllCases();

	[ParamsSource(nameof(Cases))]
	public EnvelopeAdmissionCase Case { get; set; } = null!;

	[IterationSetup]
	public void PrepareIteration() =>
		_fixture = EnvelopeAdmissionFixture.CreateAsync(Case, BatchSize, warm: true,
			EnvelopeAdmissionProbe.ExpectedBehavior).GetAwaiter().GetResult();

	[Benchmark(OperationsPerInvoke = BatchSize, Description = "Protected receive through settlement and drain")]
	public Task ReceiveBatch() => _fixture!.RunAsync();

	[IterationCleanup]
	public void FinishIteration()
	{
		if (_fixture is null)
		{
			return;
		}

		try
		{
			var measurement = _fixture.Verify("warm-batch");
			EnvelopeAdmissionProbe.WriteWarmReceipt(measurement);
		}
		finally
		{
			_fixture.DisposeAsync().AsTask().GetAwaiter().GetResult();
			_fixture = null;
		}
	}
}
