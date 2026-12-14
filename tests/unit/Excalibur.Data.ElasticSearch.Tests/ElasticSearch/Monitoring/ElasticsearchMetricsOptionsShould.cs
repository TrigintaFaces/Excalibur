// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.Metrics;

using Excalibur.Data.ElasticSearch.Monitoring;

namespace Excalibur.Data.Tests.ElasticSearch.Monitoring;

/// <summary>
/// Pins every <see cref="MetricsOptions"/> flag to the instrument it names.
/// </summary>
/// <remarks>
/// <para>
/// The observable is whether the instrument is <b>published to a listener at all</b>, not whether a
/// value was recorded. That is deliberate: an instrument a consumer declined must cost nothing at
/// startup, and startup is what an edge instance pays on every scale-out. Asserting only "no
/// measurement arrived" would pass for an implementation that still creates every instrument.
/// </para>
/// <para>
/// Before this suite none of these six flags was read anywhere in the shipped assembly, so
/// <c>Metrics:Enabled=false</c> could not turn metrics off.
/// </para>
/// </remarks>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Data)]
public sealed class ElasticsearchMetricsOptionsShould
{
	private const string OperationsInstrument = "elasticsearch_operations_total";
	private const string DurationInstrument = "elasticsearch_operation_duration_ms";
	private const string DocumentsInstrument = "elasticsearch_documents_processed";
	private const string RetriesInstrument = "elasticsearch_retries_total";
	private const string CircuitBreakerChangesInstrument = "elasticsearch_circuit_breaker_state_changes_total";
	private const string CircuitBreakerStateInstrument = "elasticsearch_circuit_breaker_state";

	[Fact]
	public void PublishNoInstrumentAtAllWhenMetricsAreDisabled()
	{
		var published = Exercise(new MetricsOptions { Enabled = false });

		// A consumer who declined metrics pays for no meter and no instrument.
		published.ShouldBeEmpty();
	}

	[Fact]
	public void PublishTheOperationAndDurationInstrumentsWhenMetricsAreEnabled()
	{
		var published = Exercise(new MetricsOptions());

		// The shipped defaults: success/failure rates and duration on, document counts off.
		published.ShouldContain(OperationsInstrument);
		published.ShouldContain(DurationInstrument);
		published.ShouldContain(RetriesInstrument);
		published.ShouldContain(CircuitBreakerChangesInstrument);
		published.ShouldNotContain(DocumentsInstrument);
	}

	[Theory]
	[InlineData(nameof(MetricsOptions.IncludeDuration), DurationInstrument)]
	[InlineData(nameof(MetricsOptions.IncludeSuccessFailureRates), OperationsInstrument)]
	[InlineData(nameof(MetricsOptions.IncludeRetryAttempts), RetriesInstrument)]
	[InlineData(nameof(MetricsOptions.IncludeCircuitBreakerState), CircuitBreakerChangesInstrument)]
	public void WithholdTheInstrumentAFlagNamesWhenThatFlagIsOff(string flag, string instrument)
	{
		var withFlagOn = Exercise(OptionsWith(flag, value: true));
		var withFlagOff = Exercise(OptionsWith(flag, value: false));

		// Both directions, so an implementation that never publishes the instrument cannot pass.
		withFlagOn.ShouldContain(instrument);
		withFlagOff.ShouldNotContain(instrument);
	}

	[Fact]
	public void WithholdTheCircuitBreakerStateGaugeWithItsCounter()
	{
		Exercise(new MetricsOptions { IncludeCircuitBreakerState = true })
			.ShouldContain(CircuitBreakerStateInstrument);
		Exercise(new MetricsOptions { IncludeCircuitBreakerState = false })
			.ShouldNotContain(CircuitBreakerStateInstrument);
	}

	[Fact]
	public void PublishTheDocumentCountInstrumentOnlyWhenAskedTo()
	{
		// Defaults to false, and was recorded regardless until this flag became live.
		Exercise(new MetricsOptions { IncludeDocumentCounts = true })
			.ShouldContain(DocumentsInstrument);
		Exercise(new MetricsOptions { IncludeDocumentCounts = false })
			.ShouldNotContain(DocumentsInstrument);
	}

	private static MetricsOptions OptionsWith(string flag, bool value) => flag switch
	{
		nameof(MetricsOptions.IncludeDuration) => new MetricsOptions { IncludeDuration = value },
		nameof(MetricsOptions.IncludeSuccessFailureRates) => new MetricsOptions { IncludeSuccessFailureRates = value },
		nameof(MetricsOptions.IncludeRetryAttempts) => new MetricsOptions { IncludeRetryAttempts = value },
		nameof(MetricsOptions.IncludeCircuitBreakerState) => new MetricsOptions { IncludeCircuitBreakerState = value },
		_ => throw new ArgumentOutOfRangeException(nameof(flag), flag, "Unmapped flag."),
	};

	/// <summary>
	/// Builds the metrics with <paramref name="options"/> under a meter name unique to this call,
	/// drives one successful operation plus a retry and a circuit-breaker change, and returns the
	/// names of the instruments the meter published.
	/// </summary>
	private static List<string> Exercise(MetricsOptions options)
	{
		var meterName = $"es.metrics.test.{Guid.NewGuid():N}";
		var published = new List<string>();

		using var listener = new MeterListener();
		listener.InstrumentPublished = (instrument, l) =>
		{
			if (string.Equals(instrument.Meter.Name, meterName, StringComparison.Ordinal))
			{
				published.Add(instrument.Name);
				l.EnableMeasurementEvents(instrument);
			}
		};
		listener.Start();

		using var factory = new global::Tests.Shared.Helpers.TestMeterFactory();
		using var metrics = new ElasticsearchMetrics(factory, meterName, version: null, options);

		using (var context = metrics.StartOperation("search", "orders"))
		{
			context.RecordSuccess(documentCount: 7);
		}

		metrics.RecordRetryAttempt("search", 1, "orders");
		metrics.RecordCircuitBreakerStateChange("closed", "open", "search");

		return published;
	}
}
