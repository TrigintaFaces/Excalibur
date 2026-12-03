// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using System.Diagnostics.CodeAnalysis;
using System.Diagnostics.Metrics;

namespace Excalibur.Dispatch.Delivery.BatchProcessing;

/// <summary>
/// Provides metrics collection for batch processing operations.
/// </summary>
public sealed class BatchProcessingMetrics : IDisposable
{
	private static readonly KeyValuePair<string, object?>[] EmptyTagList = [];

	/// <summary>
	/// Counters.
	/// </summary>
	private readonly Counter<long> _messagesProcessedCounter;

	private readonly Counter<long> _batchesProcessedCounter;
	private readonly Counter<long> _failedMessagesCounter;

	/// <summary>
	/// Histograms.
	/// </summary>
	private readonly Histogram<double> _batchSizeHistogram;

	private readonly Histogram<double> _batchDurationHistogram;
	private readonly Histogram<double> _throughputHistogram;

	// Synchronous gauges: the meter is the factory's and is shared by every instance with this name, so a
	// callback-based gauge would root each instance on it for the container's lifetime.
	private readonly Gauge<int> _currentBatchSizeGauge;
	private readonly Gauge<double> _successRateGauge;


	/// <summary>
	/// Initializes a new instance of the <see cref="BatchProcessingMetrics" /> class using an <see cref="IMeterFactory"/> for DI-managed meter lifecycle.
	/// </summary>
	/// <param name="meterFactory"> The container's meter factory, which owns and disposes the meter. </param>
	/// <param name="meterName"> The name for the metrics meter. </param>
	[SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope",
		Justification = "The meter is owned by the IMeterFactory, which disposes it with the container.")]
	public BatchProcessingMetrics(IMeterFactory meterFactory, string meterName)
	{
		ArgumentNullException.ThrowIfNull(meterFactory);
		ArgumentException.ThrowIfNullOrWhiteSpace(meterName);

		var meter = meterFactory.Create(meterName, "1.0.0");

		// Initialize counters
		_messagesProcessedCounter = meter.CreateCounter<long>(
			"dispatch.batch.messages.processed",
			"{messages}",
			"Total number of messages processed in batches");

		_batchesProcessedCounter = meter.CreateCounter<long>(
			"dispatch.batch.batches.processed",
			"{batches}",
			"Total number of batches processed");

		_failedMessagesCounter = meter.CreateCounter<long>(
			"dispatch.batch.messages.failed",
			"{messages}",
			"Total number of messages that failed processing");

		// Initialize histograms
		_batchSizeHistogram = meter.CreateHistogram<double>(
			"dispatch.batch.size",
			"{messages}",
			"Distribution of batch sizes");

		_batchDurationHistogram = meter.CreateHistogram<double>(
			"dispatch.batch.processing.duration",
			"s",
			"Time taken to process batches");

		_throughputHistogram = meter.CreateHistogram<double>(
			"dispatch.batch.throughput",
			"messages/second",
			"Messages processed per second");

		// Initialize gauges
		_currentBatchSizeGauge = meter.CreateGauge<int>(
			"dispatch.batch.current_size",
			"{messages}",
			"Current batch size being used");

		_successRateGauge = meter.CreateGauge<double>(
			"dispatch.batch.success_rate",
			"1",
			"Current success rate for batch processing");
	}

	/// <summary>
	/// Records metrics for a completed batch.
	/// </summary>
	public void RecordBatchCompleted(
		int batchSize,
		int successfulCount,
		int failedCount,
		TimeSpan duration,
		Dictionary<string, object?>? tags = null)
	{
		var totalProcessed = successfulCount + failedCount;
		var successRate = totalProcessed > 0 ? (double)successfulCount / totalProcessed : 0;
		var throughput = duration.TotalSeconds > 0 ? totalProcessed / duration.TotalSeconds : 0;

		// Update counters
		var tagList = CreateTagList(tags);
		_messagesProcessedCounter.Add(successfulCount, tagList);
		_failedMessagesCounter.Add(failedCount, tagList);
		_batchesProcessedCounter.Add(1, tagList);

		// Update histograms
		_batchSizeHistogram.Record(batchSize, tagList);
		_batchDurationHistogram.Record(duration.TotalSeconds, tagList);
		_throughputHistogram.Record(throughput, tagList);

		// Update gauges
		_currentBatchSizeGauge.Record(batchSize, tagList);
		_successRateGauge.Record(successRate, tagList);
	}

	/// <summary>
	/// Records a batch processing failure.
	/// </summary>
	public void RecordBatchFailure(Exception exception, Dictionary<string, object?>? tags = null)
	{
		// OTel exception recording is handled by Activity spans in the processor
		_ = exception;
		_ = tags;
	}

	/// <summary>
	/// Releases the metrics resources.
	/// </summary>
	/// <remarks>
	/// The meter belongs to the <see cref="IMeterFactory"/>, which hands the same meter to every instance with this
	/// name and disposes it with the container, so it is deliberately not disposed here.
	/// </remarks>
	public void Dispose()
	{
	}

	private static KeyValuePair<string, object?>[] CreateTagList(Dictionary<string, object?>? tags)
	{
		if (tags is null || tags.Count == 0)
		{
			return EmptyTagList;
		}

		var tagList = new KeyValuePair<string, object?>[tags.Count];
		var index = 0;
		foreach (var tag in tags)
		{
			tagList[index++] = tag;
		}

		return tagList;
	}

}
