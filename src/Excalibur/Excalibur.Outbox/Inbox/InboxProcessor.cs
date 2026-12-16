// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

using Excalibur.Dispatch.Delivery.BatchProcessing;
using Excalibur.Dispatch.Delivery.Registry;
using Excalibur.Dispatch.Diagnostics;
using Excalibur.Dispatch.ErrorHandling;
using Excalibur.Dispatch.Features;
using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.Options.Delivery;
using Excalibur.Dispatch.Resilience;
using Excalibur.Dispatch.Serialization;
using Excalibur.Outbox.Diagnostics;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using DeliveryMetadata = Excalibur.Dispatch.Messaging.MessageMetadata;

namespace Excalibur.Dispatch.Delivery;

/// <summary>
/// Provides the core implementation of the inbox pattern for reliable message processing with effectively-once processing. Delivery
/// remains at-least-once and handlers must be idempotent. This
/// processor coordinates between message storage, deduplication tracking, and the message dispatching infrastructure.
/// </summary>
/// <remarks>
/// <para>
/// The InboxProcessor implements a producer-consumer pattern where messages are loaded from persistent storage in batches and processed
/// through the message pipeline. It provides configurable batching, parallel processing, retry handling, and comprehensive metrics
/// collection. The processor is designed for high-throughput scenarios while maintaining reliability and observability requirements of
/// enterprise messaging systems.
/// </para>
/// <para>
/// CA1506 suppressed: InboxProcessor is a core coordinator that legitimately orchestrates message processing through multiple subsystems
/// (batching, telemetry, persistence, scheduling, error handling, serialization). High coupling is inherent to its coordination
/// responsibilities and cannot be reduced without fragmenting cohesive functionality.
/// </para>
/// </remarks>
[SuppressMessage("Maintainability", "CA1506:Avoid excessive class coupling",
	Justification = "Core coordinator that legitimately orchestrates message processing through multiple subsystems")]
public sealed partial class InboxProcessor : IInboxProcessor
{
	/// <summary>
	/// Format marker byte for MemoryPack envelope format. Binary envelope data starts with 0x01, while JSON data starts with 0x7B ('{').
	/// </summary>
	private const byte EnvelopeFormatMarker = 0x01;

	/// <summary>
	/// Cached composite format for performance.
	/// </summary>
	private static readonly CompositeFormat AttemptedToRunWithoutCallingInitFormat =
		CompositeFormat.Parse(ErrorConstants.AttemptedToRunWithoutCallingInit);

	private readonly InboxOptions _options;
	// One queue per run: the producer completes it when it stops, which is what ends that run's consumer.
	private Channel<InboxWorkItem> _inboxMessages;
	private readonly int _queueCapacity;

	// Constant metric tag set — hoisted to avoid allocating a new dictionary on every batch completion.
	private static readonly Dictionary<string, object?> ProcessorTypeTags =
		new(StringComparer.Ordinal) { ["ProcessorType"] = "Inbox" };

	// Per-instance metric tag set (option-derived, stable for the processor's lifetime), built once in the
	// constructor rather than per batch. Treated as read-only by the metrics recorder.
	private readonly Dictionary<string, object?> _batchCompletionTags;
	private readonly IInboxStore _inboxStore;

	// Non-null only when the store declares the lease protocol. This is the drain's ONLY cross-instance
	// fence: the read that produced the batch takes no term, so without this a second processor selects
	// and dispatches the same entries. Null means the drain is unfenced and the exclusive entry-lifecycle access
	// obligation applies.
	private readonly ILeasedInboxStore? _leasedStore;
	private readonly IServiceProvider _serviceProvider;
	private readonly DispatchJsonSerializer _serializer;
	private readonly IPayloadSerializer? _payloadSerializer;
	private readonly IBinaryEnvelopeDeserializer? _envelopeDeserializer;
	private readonly ILogger<InboxProcessor> _logger;
	private readonly BatchProcessingMetrics _batchMetrics;
	private readonly DynamicBatchSizeCalculator? _batchSizeCalculator;

	// Deduplication
	private readonly IDeduplicationStore? _deduplicationStore;

	// Resilience components
	private readonly IDeadLetterQueue _deadLetterQueue;

	private readonly ITransportCircuitBreakerRegistry _circuitBreakerRegistry;
	private readonly IBackoffCalculator _backoffCalculator;
	private readonly DeliveryGuaranteeOptions _deliveryGuaranteeOptions;

	private int _disposedFlag;

	private Task? _producerTask;

	private Task<int>? _consumerTask;

	private volatile bool _producerStopped;

	private string? _dispatcherId;


	/// <summary>
	/// Initializes a new instance of the <see cref="InboxProcessor" /> class with the specified dependencies and configuration options for
	/// message. processing operations.
	/// </summary>
	/// <param name="options"> Configuration options controlling inbox processing behavior and performance characteristics. </param>
	/// <param name="inboxStore"> The storage service for persistent inbox message operations. </param>
	/// <param name="serviceProvider"> Service provider for dependency injection and handler activation. </param>
	/// <param name="serializer"> JSON serializer for message serialization and deserialization operations. </param>
	/// <param name="logger"> Logger for diagnostic and operational messaging. </param>
	/// <param name="envelopeDeserializer"> Optional binary envelope deserializer for high-performance binary envelope support. </param>
	/// <param name="deadLetterQueue"> Explicit dead letter queue for failed messages. Null is rejected; pass NullDeadLetterQueue.Instance to intentionally discard. </param>
	/// <param name="circuitBreakerRegistry">
	/// Required circuit breaker registry for message-type resilience. It is required rather than optional
	/// because a drain that silently ran without a circuit breaker was indistinguishable from one that had
	/// a working breaker, and the difference only became visible under a failing transport.
	/// </param>
	/// <param name="backoffCalculator"> Optional backoff calculator for retry delays. Uses ExponentialBackoffCalculator if not provided. </param>
	/// <param name="deliveryGuaranteeOptions"> Optional delivery guarantee options. Uses default at-least-once semantics if not provided. </param>
	/// <param name="deduplicationStore">
	/// Optional deduplication store. When provided, a delivery whose identity is already recorded is
	/// skipped. <b>This does NOT give you exactly-once, and you must not drop your own idempotency on the
	/// strength of it.</b> The guarantee remains at-least-once: the record is written AFTER the handler
	/// returns, so a process that dies between the two re-delivers, and a store that declares no lease
	/// protocol has no atomic claim to serialise concurrent drains.
	/// <para>
	/// Two obligations fall on the store, and neither is expressible in its signature. It MUST compare
	/// identities by <b>ordinal</b> equality: the identity is a composed triple of tenant, message id and
	/// handler type, so a store that case-folds, trims or Unicode-normalises keys re-collides identities
	/// the framework separated, and does so inside the store where nothing here can observe it. And it
	/// MUST NOT truncate or fold an identity to fit a bounded key: the identity is materially longer than
	/// a bare message id, since it carries a fully-qualified handler type name, so a fixed-width column or
	/// bounded document id that silently shortens it reintroduces exactly the cross-tenant collision the
	/// composed identity exists to prevent. Throwing on an over-long key is correct and loud; truncating
	/// is silent and unrecoverable.
	/// </para>
	/// </param>
	/// <param name="payloadSerializer">
	/// Optional pluggable payload serializer. Must be the same one the inbox writes through: a payload it
	/// wrote names its serializer in a leading magic byte and is read back through that serializer, so a
	/// binary format such as MessagePack or Protobuf drains as written rather than being handed to the JSON
	/// reader. Entries written before one was configured are raw JSON and keep the JSON path.
	/// </param>
	/// <exception cref="ArgumentNullException"> Thrown when any required parameter is null. </exception>
	/// <exception cref="InvalidOperationException"> Thrown when configuration options are invalid or inconsistent. </exception>
	/// <remarks>
	/// The constructor validates configuration options and initializes internal components including the message queue, batch processing
	/// metrics, and dynamic batch sizing calculator if enabled. Queue capacity must be at least as large as the producer batch size to
	/// ensure proper operation.
	/// </remarks>
	public InboxProcessor(
		IOptions<InboxOptions> options,
		IInboxStore inboxStore,
		IServiceProvider serviceProvider,
		DispatchJsonSerializer serializer,
		ILogger<InboxProcessor> logger,
		ITransportCircuitBreakerRegistry circuitBreakerRegistry,
		IBinaryEnvelopeDeserializer? envelopeDeserializer = null,
		IDeadLetterQueue? deadLetterQueue = null,
		IBackoffCalculator? backoffCalculator = null,
		IOptions<DeliveryGuaranteeOptions>? deliveryGuaranteeOptions = null,
		IDeduplicationStore? deduplicationStore = null,
		IPayloadSerializer? payloadSerializer = null)
	{
		ArgumentNullException.ThrowIfNull(options);
		ArgumentNullException.ThrowIfNull(inboxStore);
		ArgumentNullException.ThrowIfNull(serviceProvider);
		ArgumentNullException.ThrowIfNull(circuitBreakerRegistry);
		ArgumentNullException.ThrowIfNull(logger);

		_deadLetterQueue = deadLetterQueue
			?? throw new InvalidOperationException(Microsoft.Extensions.DependencyInjection.OutboxServiceCollectionExtensions.MissingDeadLetterQueueMessage);

		_options = options.Value;

		_batchCompletionTags = new Dictionary<string, object?>(StringComparer.Ordinal)
		{
			["ProcessorType"] = "Inbox",
			["ParallelDegree"] = _options.Capacity.ParallelProcessingDegree,
			["BatchOperationsEnabled"] = _options.BatchTuning.EnableBatchDatabaseOperations,
		};

		if (_options.Capacity.QueueCapacity < _options.Capacity.ProducerBatchSize)
		{
			throw new InvalidOperationException(
				Excalibur.Outbox.Resources.InboxProcessor_QueueCapacityCannotBeLessThanProducerBatchSize);
		}

		_inboxStore = inboxStore;

		// The drain's cross-instance fence, when the store offers one. Probed through the EFFECTIVE
		// capability rather than a bare type check, for the same reason the backoff probe is: a decorator
		// can implement ILeasedInboxStore in order to forward it while wrapping an inner store that cannot
		// lease. Selecting such a decorator here would report a lease that no store ever took, which is
		// worse than taking none -- an unfenced drain that believes it is fenced.
		var supportsLeasedClaim = inboxStore is IInboxStoreCapabilities leaseCapabilities
			? leaseCapabilities.SupportsLeasedClaim
			: inboxStore is ILeasedInboxStore;

		_leasedStore = supportsLeasedClaim ? inboxStore as ILeasedInboxStore : null;
		_serviceProvider = serviceProvider;
		_serializer = serializer;
		_payloadSerializer = payloadSerializer;
		_envelopeDeserializer = envelopeDeserializer;
		_logger = logger;
		_queueCapacity = _options.Capacity.QueueCapacity;
		_inboxMessages = CreateQueue();
		_batchMetrics = new BatchProcessingMetrics(
			serviceProvider.GetService(typeof(IMeterFactory)) as IMeterFactory
				?? throw new InvalidOperationException(Excalibur.Outbox.Resources.OutboxProcessor_MeterFactoryNotRegistered),
			$"InboxProcessor.{nameof(BatchProcessingMetrics)}");

		// Initialize deduplication (opt-in)
		_deduplicationStore = deduplicationStore;

		// Explicit discard remains available and is observable.
		_circuitBreakerRegistry = circuitBreakerRegistry;

		if (deadLetterQueue is NullDeadLetterQueue)
		{
			LogDeadLetterQueueNotConfigured();
		}
		_backoffCalculator = backoffCalculator ?? ExponentialBackoffCalculator.CreateForMessageQueue();
		_deliveryGuaranteeOptions = deliveryGuaranteeOptions?.Value ?? new DeliveryGuaranteeOptions();

		if (_options.BatchTuning.EnableDynamicBatchSizing)
		{
			_batchSizeCalculator = new DynamicBatchSizeCalculator(
				_options.BatchTuning.MinBatchSize,
				_options.BatchTuning.MaxBatchSize,
				_options.Capacity.ConsumerBatchSize);
		}
	}

	/// <summary>
	/// Initializes the inbox processor with the specified dispatcher identifier, preparing internal data structures and coordination
	/// mechanisms for message processing operations.
	/// </summary>
	/// <param name="dispatcherId"> Unique identifier for this dispatcher instance used for coordination and tracking. </param>
	/// <exception cref="ArgumentException"> Thrown when dispatcherId is null, empty, or whitespace. </exception>
	/// <remarks>
	/// This method must be called before DispatchPendingMessagesAsync to properly initialize the processor state. It sets up the
	/// instance-aware queue for message deduplication and coordination between producer and consumer operations.
	/// </remarks>
	public void Init(string dispatcherId)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(dispatcherId);

		_dispatcherId = dispatcherId;
	}

	/// <summary>
	/// Asynchronously processes all pending messages in the inbox using a producer-consumer pattern, ensuring effectively-once
	/// processing (a redelivered message is skipped, not reprocessed) and proper error handling throughout the operation.
	/// </summary>
	/// <param name="cancellationToken"> Token to monitor for cancellation requests during processing. </param>
	/// <returns>
	/// A task representing the asynchronous operation, containing the total number of messages successfully processed during this execution.
	/// </returns>
	/// <exception cref="ObjectDisposedException"> Thrown if the processor has been disposed. </exception>
	/// <exception cref="InvalidOperationException"> Thrown if Init has not been called before this method. </exception>
	/// <remarks>
	/// This method coordinates producer and consumer tasks where the producer loads messages from storage into an internal queue, and the
	/// consumer processes messages through the dispatch pipeline. Both tasks run concurrently to maximize throughput while maintaining
	/// proper resource utilization and error handling.
	/// </remarks>
	public async Task<int> DispatchPendingMessagesAsync(CancellationToken cancellationToken)
	{
		ObjectDisposedException.ThrowIf(_disposedFlag == 1, this);

		if (string.IsNullOrWhiteSpace(_dispatcherId))
		{
			throw new InvalidOperationException(string.Format(CultureInfo.InvariantCulture, AttemptedToRunWithoutCallingInitFormat,
				nameof(DispatchPendingMessagesAsync), nameof(Init)));
		}

		// A processor is run again after a run that ended, including one whose read failed. The run that ended
		// completed its queue, and a completed queue accepts nothing, so a later run that reused it would read
		// entries from the store and fail to hand any of them to its consumer.
		if (_producerStopped)
		{
			_inboxMessages = CreateQueue();
			_producerStopped = false;
		}

		_producerTask = Task.Factory
			.StartNew(
				() => ProducerLoopAsync(cancellationToken),
				cancellationToken,
				TaskCreationOptions.LongRunning | TaskCreationOptions.DenyChildAttach,
				TaskScheduler.Default)
			.Unwrap();
		_consumerTask = Task.Factory
			.StartNew(
				() => ConsumerLoopAsync(cancellationToken),
				cancellationToken,
				TaskCreationOptions.LongRunning | TaskCreationOptions.DenyChildAttach,
				TaskScheduler.Default)
			.Unwrap();

		try
		{
			await _producerTask.ConfigureAwait(false);
		}
		catch
		{
			// The producer's failure is what the caller is told. Its consumer still ends, because the producer
			// completed the queue; wait for it here so that a later run never overlaps this run's consumer.
			await ((Task)_consumerTask).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
			throw;
		}

		var consumerResult = await _consumerTask.ConfigureAwait(false);

		return consumerResult;
	}

	/// <summary>
	/// Asynchronously releases all resources used by the InboxProcessor, including internal queues, tasks, and any disposable dependencies.
	/// This method ensures proper cleanup and resource release.
	/// </summary>
	/// <returns> A ValueTask representing the asynchronous dispose operation. </returns>
	/// <remarks>
	/// This method implements the async dispose pattern and ensures that all internal resources are properly cleaned up, including stopping
	/// any running producer/consumer tasks and disposing of queue structures and metrics collectors. The method is safe to call multiple times.
	/// </remarks>
	public async ValueTask DisposeAsync()
	{
		await DisposeCoreAsync().ConfigureAwait(false);
		GC.SuppressFinalize(this);
	}

	private Channel<InboxWorkItem> CreateQueue() =>
		Channel.CreateBounded<InboxWorkItem>(new BoundedChannelOptions(_queueCapacity)
		{
			FullMode = BoundedChannelFullMode.Wait,
			SingleReader = false,
			SingleWriter = false,
			AllowSynchronousContinuations = false,
		});

	/// <summary>
	/// Checks if the payload data is in binary envelope format.
	/// </summary>
	/// <param name="payload"> The payload data to check. </param>
	/// <returns> True if payload starts with envelope format marker (0x01), false otherwise. </returns>
	private static bool IsEnvelopeFormat(byte[]? payload) =>
		payload is { Length: > 0 } && payload[0] == EnvelopeFormatMarker;

	/// <summary>
	/// Converts an InboxEntry from the store to an IInboxMessage using legacy format.
	/// </summary>
	/// <param name="entry"> The inbox entry to convert. </param>
	/// <returns> An IInboxMessage representing the entry. </returns>
	private static InboxMessage ConvertToInboxMessageLegacy(InboxEntry entry)
	{
		ArgumentNullException.ThrowIfNull(entry);

		// Convert metadata dictionary to JSON string (using source-generated context for AOT compatibility)
		var metadataJson = entry.Metadata?.Count > 0
			? JsonSerializer.Serialize(entry.Metadata, CoreMessageJsonContext.Default.DictionaryStringObject)
			: "{}";

		// Carry the stored payload through as raw bytes. Encoding it as text here would corrupt any binary
		// payload (a configured payload serializer emits a magic-byte-prefixed binary encoding) and the
		// drain's deserializer reads the bytes directly.
		var body = entry.Payload ?? [];

		// Use object initializer syntax to set required properties
		return new InboxMessage
		{
			ExternalMessageId = entry.MessageId,
			MessageType = entry.MessageType,
			MessageMetadata = metadataJson,
			MessageBody = body,
			ReceivedAt = entry.ReceivedAt,
			Attempts = entry.RetryCount,
			TenantId = entry.TenantId,
		};
	}

	/// <summary>
	/// Deserializes a stored payload back through the serializer that wrote it.
	/// </summary>
	/// <param name="payload"> The stored payload bytes. </param>
	/// <param name="type"> The resolved message type. </param>
	/// <returns> The deserialized message, or <see langword="null" /> when the serializer yields none. </returns>
	/// <remarks>
	/// A payload written through <see cref="IPayloadSerializer" /> is magic-byte-prefixed and may be binary,
	/// so it is read back through the same facade rather than the JSON reader, which structurally cannot
	/// parse it. Entries written before a payload serializer was configured are raw UTF-8 JSON and are
	/// recognised by their opening brace or bracket, so a store holding both formats drains either way.
	/// </remarks>
	[RequiresUnreferencedCode("Uses DeserializeFromUtf8 with runtime type resolution from MessageTypeRegistry")]
	[RequiresDynamicCode("Calls Excalibur.Dispatch.Serialization.DispatchJsonSerializer.DeserializeFromUtf8(ReadOnlySpan<Byte>, Type)")]
	private object? DeserializePayload(byte[] payload, Type type) =>
		_payloadSerializer is not null && !IsRawJsonPayload(payload)
			? _payloadSerializer.DeserializeObject(payload, type)
			: _serializer.DeserializeFromUtf8(payload, type);

	/// <summary>
	/// Describes why a stored payload could not be read, without echoing the payload itself.
	/// </summary>
	/// <param name="payload"> The stored payload bytes. </param>
	/// <returns> A diagnostic sentence naming the likely cause. </returns>
	private string DescribeUnreadablePayload(byte[] payload) =>
		payload is not { Length: > 0 }
			? "The stored payload is empty."
			: $"The stored payload begins 0x{payload[0]:X2} and is {payload.Length} bytes; it was read back through "
			  + (IsRawJsonPayload(payload) || _payloadSerializer is null
				  ? "the JSON reader. Either the bytes are not UTF-8 JSON, or they were written by a payload "
					+ "serializer that is no longer registered on this host."
				  : "the configured payload serializer, which could not read them. Either the serializer that "
					+ "wrote the entry is no longer registered on this host, or the payload is corrupt.");

	/// <summary>
	/// Reports whether a stored payload is raw UTF-8 JSON rather than a magic-byte-prefixed payload.
	/// </summary>
	/// <param name="payload"> The stored payload bytes. </param>
	/// <returns> <see langword="true" /> when the payload opens a JSON object or array. </returns>
	private static bool IsRawJsonPayload(byte[] payload) => payload is [(byte)'{' or (byte)'[', ..];

	private static async ValueTask SafeDisposeAsync(object resource)
	{
		if (resource is IAsyncDisposable resourceAsyncDisposable)
		{
			await resourceAsyncDisposable.DisposeAsync().ConfigureAwait(false);
			return;
		}

		if (resource is IDisposable disposable)
		{
			disposable.Dispose();
		}
	}

	/// <summary>
	/// Converts an InboxEntry from the store to an IInboxMessage for processing. Handles both binary envelope format and legacy
	/// JSON/Base64 format.
	/// </summary>
	/// <param name="entry"> The inbox entry to convert. </param>
	/// <returns> An IInboxMessage representing the entry. </returns>
	private InboxMessage ConvertToInboxMessageWithEnvelopeSupport(InboxEntry entry)
	{
		ArgumentNullException.ThrowIfNull(entry);

		// Check if payload is in binary envelope format and we have a deserializer
		if (_envelopeDeserializer is not null && IsEnvelopeFormat(entry.Payload))
		{
			// Skip the format marker byte and deserialize the envelope
			var envelopeData = entry.Payload.AsSpan(1);
			var envelope = DeserializeEnvelope(envelopeData);

			if (envelope is not null)
			{
				// Convert envelope metadata back to JSON string
				var metadataJson = envelope.Metadata?.Count > 0
					? JsonSerializer.Serialize(envelope.Metadata, CoreMessageJsonContext.Default.DictionaryStringString)
					: "{}";

				// Carry the envelope payload through as raw bytes, for the same reason as the legacy path.
				var body = envelope.Payload;

				return new InboxMessage
				{
					// THE ENTRY KEY, NOT THE ENVELOPE'S OWN ID. This drain already holds a lease keyed on
					// entry.MessageId, and the dispatch below seeds context.MessageId from this field, which
					// the inbox stage resolves and compares against the lease it was handed. Carrying the
					// envelope's producer-minted Guid here made those two values different, so the stage
					// asked the store for a lease this caller was already holding and was refused. The
					// legacy path above has always used entry.MessageId; only the envelope path diverged.
					//
					// WHAT THAT ACTUALLY COST, measured against a real store rather than reasoned, because
					// the first account of it written here was wrong and is quoted below so anyone who
					// absorbed it recognises it: "suppressed the handler as a duplicate, and the drain then
					// finalized the entry Processed while reporting success."
					//
					// It did not. The refusal check below returns BEFORE both the deduplication record and
					// the finalize, precisely so that an invocation which never happened is not marked
					// processed. The two real consequences were:
					//
					//   * a PHANTOM SECOND ROW per delivery. With no row under the producer's Guid the
					//     store GRANTS a fresh lease, so the stage claimed and finalized an entry keyed by
					//     an identity no caller addresses, while the real entry's accounting happened
					//     elsewhere. The handler did run, once.
					//   * an entry LEFT IN Processing. Where a row under that Guid already existed -- which
					//     is the normal state, since the receive path keys an envelope delivery by the
					//     envelope's own id -- the refusal arrived after this drain had already claimed the
					//     entry, so it was abandoned mid-transition rather than returned to Failed. An
					//     entry in Processing looks in flight to whoever reads it.
					//
					// Both are loud rather than silent: the refusal is logged on every pass. The second was
					// observed, not predicted -- the arm that catches it asserts the entry's terminal state
					// as its own subject so the observation cannot be skipped by an earlier assertion.
					ExternalMessageId = entry.MessageId,
					MessageType = envelope.MessageType ?? entry.MessageType,
					MessageMetadata = metadataJson,
					MessageBody = body,
					ReceivedAt = envelope.Timestamp,
					Attempts = entry.RetryCount,
					TenantId = entry.TenantId,
				};
			}
		}

		// Fallback to legacy format conversion
		return ConvertToInboxMessageLegacy(entry);
	}

	/// <summary>
	/// Deserializes an inbox envelope from binary format using the registered envelope deserializer.
	/// </summary>
	/// <param name="data"> The serialized envelope data. </param>
	/// <returns> The deserialized envelope data, or null if no envelope deserializer is configured. </returns>
	private EnvelopeData? DeserializeEnvelope(ReadOnlySpan<byte> data)
	{
		return _envelopeDeserializer?.DeserializeInboxEnvelope(data);
	}

	private async ValueTask DisposeCoreAsync()
	{
		if (Interlocked.CompareExchange(ref _disposedFlag, 1, 0) == 1)
		{
			return;
		}

		LogDisposingResources();

		try
		{
			if (_consumerTask is { IsCompleted: false })
			{
				LogConsumerNotCompleted();
				try
				{
					_ = await _consumerTask.WaitAsync(TimeSpan.FromSeconds(30), CancellationToken.None).ConfigureAwait(false);
				}
				catch (TimeoutException ex)
				{
					LogConsumerTimeout(ex);
				}
			}

			if (_producerTask is not null)
			{
				await SafeDisposeAsync(_producerTask).ConfigureAwait(false);
			}

			if (_consumerTask is not null)
			{
				await SafeDisposeAsync(_consumerTask).ConfigureAwait(false);
			}

			_ = _inboxMessages.Writer.TryComplete();

			_batchMetrics?.Dispose();
		}
		catch (Exception ex)
		{
			LogDisposeError(ex);
		}
	}

	private async Task ProducerLoopAsync(CancellationToken cancellationToken)
	{
		try
		{
			var totalQueued = 0;
			var reachedLimit = false;

			// Guards against queueing the same unit of work twice within this run. The unit of work is the
			// composite (MessageId, HandlerType) — the pair the work item carries and every completion path
			// marks — because one message can have an entry per handler. Keyed on MessageId alone, only the
			// first handler's entry was queued per run and the rest waited for a later one.
			//
			// This set is per-processor and in-process: it excludes a duplicate WITHIN one run and nothing
			// wider. It is not a cross-instance fence and must not be read as one -- there is no store-side
			// reservation behind it. The drain's read is a plain query that takes no term on the rows it
			// returns, so a second processor selects the same entries and dispatches them too. That is the
			// drain's single-in-flight gap, stated in the package's architecture notes.
			var queuedThisRun = new HashSet<(string MessageId, string HandlerType)>();

			while (!cancellationToken.IsCancellationRequested && !reachedLimit)
			{
				var availableSlots = Math.Max(0, _queueCapacity - _inboxMessages.Reader.Count);
				var remainingMessages = _options.Capacity.PerRunTotal > 0 ? _options.Capacity.PerRunTotal - totalQueued : _options.Capacity.ProducerBatchSize;
				var batchSize = Math.Min(_options.Capacity.ProducerBatchSize, remainingMessages);

				if (availableSlots < batchSize)
				{
					// Event-driven wait: block until channel has capacity. This is more efficient than polling with Task.Delay
					if (!await _inboxMessages.Writer.WaitToWriteAsync(cancellationToken).ConfigureAwait(false))
					{
						// Channel completed, stop producing
						break;
					}

					continue;
				}

				var batch = await ReadRetryableEntriesAsync(batchSize, cancellationToken).ConfigureAwait(false);

				if (batch.Count == 0)
				{
					LogNoInboxRecord(_dispatcherId!);

					break;
				}

				LogEnqueuingBatch(batch.Count);

				foreach (var inboxRecord in batch)
				{
					if (queuedThisRun.Add((inboxRecord.MessageId, inboxRecord.HandlerType)))
					{
						var inboxMessage = ConvertToInboxMessageWithEnvelopeSupport(inboxRecord);
						var workItem = new InboxWorkItem(inboxMessage, inboxRecord.MessageId, inboxRecord.HandlerType);
						await _inboxMessages.Writer.WriteAsync(workItem, cancellationToken).ConfigureAwait(false);
						totalQueued++;
					}
				}

				reachedLimit = _options.Capacity.PerRunTotal > 0 && totalQueued >= _options.Capacity.PerRunTotal;

				BackgroundServiceMetrics.RecordMessagesProcessed(BackgroundServiceTypes.Inbox, BackgroundServiceOperations.Pending, batch.Count);
			}
		}
		catch (OperationCanceledException ex) when (ex.CancellationToken.IsCancellationRequested)
		{
			LogProducerCanceled();
		}
		catch (Exception ex)
		{
			LogProducerError(ex);

			throw;
		}
		finally
		{
			_producerStopped = true;
			_inboxMessages.Writer.Complete();

			LogProducerCompleted();
		}
	}

	[UnconditionalSuppressMessage(
		"ReflectionAnalysis",
		"IL2026:RequiresUnreferencedCode",
		Justification =
			"Inbox processing uses runtime type resolution from MessageTypeRegistry; reflection is intentional.")]
	private async Task<int> ConsumerLoopAsync(CancellationToken cancellationToken)
	{
		var totalProcessedCount = 0;

		try
		{
			while (!cancellationToken.IsCancellationRequested)
			{
				if (_disposedFlag == 1)
				{
					LogConsumerDisposalRequested();
					break;
				}

				if (_producerStopped && _inboxMessages.Reader.Count == 0)
				{
					LogConsumerExiting();

					break;
				}

				var batchSize = _batchSizeCalculator?.CurrentBatchSize ?? _options.Capacity.ConsumerBatchSize;
				var batch = await ChannelBatchUtilities.DequeueBatchAsync(_inboxMessages.Reader, batchSize, cancellationToken)
					.ConfigureAwait(false);

				if (batch.Length == 0)
				{
					continue;
				}

				var stopwatch = ValueStopwatch.StartNew();

				// One drain path, whatever the parallel degree. A degree of 1 is the degree-1 case of the
				// batch path, not a separate algorithm: Batching.ProcessBatchAsync at degree 1 is a
				// sequential loop. The hand-rolled sequential branch this replaces dispatched the handler
				// and then recorded NOTHING -- no processed mark, no failure mark, no attempt, no
				// dead-letter, and no try -- so the entry stayed re-admittable and its handler ran again on
				// every pass, unbounded. It was reachable by default (the degree defaults to 1). Two
				// implementations of one invariant is what let them drift; there is now one.
				var processedCount = await ProcessBatchParallelAsync(batch, cancellationToken).ConfigureAwait(false);
				totalProcessedCount += processedCount;

				// Record batch metrics
				var duration = stopwatch.Elapsed;
				_batchMetrics.RecordBatchCompleted(
					batch.Length,
					batch.Length, // Will be updated with actual success/failure counts
					0,
					duration,
					ProcessorTypeTags);

				BackgroundServiceMetrics.RecordMessagesProcessed(BackgroundServiceTypes.Inbox, BackgroundServiceOperations.Dispatch, totalProcessedCount);
			}
		}
		catch (OperationCanceledException ex) when (ex.CancellationToken.IsCancellationRequested)
		{
			LogConsumerCanceled();
		}
		catch (Exception ex)
		{
			LogConsumerError(ex);

			throw;
		}

		LogProcessingComplete(totalProcessedCount);

		BackgroundServiceMetrics.RecordProcessingCycle(BackgroundServiceTypes.Inbox, totalProcessedCount > 0 ? BackgroundServiceResults.Success : BackgroundServiceResults.Empty);

		return totalProcessedCount;
	}

	/// <summary>
	/// Reads the next batch of retry-eligible entries. This is a <b>plain query</b>: it takes no ownership
	/// term on the rows it returns and writes nothing.
	/// </summary>
	/// <remarks>
	/// The name says read, not reserve, because nothing here reserves. An earlier name promised a
	/// reservation this method never performed, which is the kind of claim a second drain relies on and
	/// does not get: two processors issuing this read select the same entries and both dispatch them.
	/// </remarks>
	private async Task<IReadOnlyCollection<InboxEntry>> ReadRetryableEntriesAsync(int batchSize, CancellationToken cancellationToken)
	{
		// The failure count selects handler work versus DLQ-only recovery, never invisibility.
		// Ordinary inbound failures can exhaust the budget before this processor first sees an entry.
		// Only an explicitly acknowledged recovery disposition excludes that failed entry.
		var admin = (IInboxStoreAdmin)_inboxStore;

		// Re-admission throttle (SA Option C — two-layer): the PRIMARY throttle is per-entry
		// NextAttemptAt persisted by IBackoffSchedulableInboxStore (real exponential backoff). This
		// olderThan value is the small always-on FAIL-SAFE floor -- the BASE retry delay, NOT a magic
		// 5-min window -- so "immediate re-admit" is structurally inexpressible for ANY store/decorator
		// (no tight loop), while being <= the smallest backoff step so it never dominates a sub-5-min step.
		var reAdmissionFloor = DateTimeOffset.UtcNow - _backoffCalculator.CalculateDelay(1);
		var records = await admin
			.GetAllTenantsRecoveryEntriesAsync(reAdmissionFloor, batchSize, cancellationToken)
			.ConfigureAwait(false);

		return records.ToList().AsReadOnly();
	}

	/// <summary>
	/// Builds the identity this entry presents to the deduplication store.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <b>The triple, not the message id.</b> An inbox entry is identified by
	/// <c>(TenantId, MessageId, HandlerType)</c> and the guarantee doc states that in terms: two tenants
	/// presenting the same <c>(MessageId, HandlerType)</c> must never deduplicate against each other, and
	/// one message's several handlers are separate obligations. The deduplication store is the third
	/// consumer of that identity, after the atomic claim and the finalize write, and it is the one that
	/// used to key on the bare message id.
	/// </para>
	/// <para>
	/// <b>Why a short identity is silent and permanent rather than merely wrong.</b> A shorter key makes a
	/// sibling handler's entry, or another tenant's entry, read as already handled; the drain then
	/// finalizes it processed with no invocation at all. Nothing raises, nothing dead-letters, and the
	/// record outlives the entry, so a later redelivery is suppressed too. The failure direction is the
	/// property worth testing.
	/// </para>
	/// <para>
	/// <b>Composed, not interpolated.</b> The join goes through <see cref="SegmentedKey"/> because its
	/// escape alphabet excludes the separator, so no term can forge a boundary. String interpolation would
	/// be a join that is merely unlikely to collide, and a collision here is a dropped message on the
	/// success path rather than an error.
	/// </para>
	/// <para>
	/// <b>What composing does NOT do, corrected here because this comment previously claimed it.</b> It
	/// said "a triple that cannot be composed is refused rather than truncated". That is false:
	/// <c>SegmentedKey.Compose(string, string, string)</c> null-checks its three arguments and
	/// concatenates, so there is no triple it declines and no length it refuses. Refusal semantics belong
	/// to the provider document-id composers, not to this method. The obligation not to truncate or fold
	/// an identity falls on the deduplication store and is stated on
	/// <see cref="IDeduplicationStore"/> — which this sentence contradicted while sitting one file away
	/// from it.
	/// </para>
	/// </remarks>
	private static string DeduplicationIdentity(string tenantId, string messageId, string handlerType) =>
		SegmentedKey.Compose(tenantId, messageId, handlerType);

	/// <summary>
	/// Checks if a message is a duplicate using the deduplication store (if configured).
	/// Returns true if the message should be skipped.
	/// </summary>
	/// <remarks>
	/// <b>Why this does not use <c>IDeduplicationStore.CheckAndMarkAsync</c>, which is atomic and sits
	/// unused on the same interface.</b> That method marks at CHECK time, before the handler runs. A
	/// handler that then faults would leave a durable record asserting the message was handled while the
	/// entry goes failed and is re-admitted, and the next drain would read that record and finalize the
	/// entry processed with no invocation ever having happened. That is the unrecoverable loss this path
	/// is built to avoid, which is why the check and the write are deliberately separated by the handler
	/// and only the final write is terminal. An unused atomic primitive beside a non-atomic pair reads as
	/// a defect; here it is the correct choice, and this note exists so the next reader does not "fix" it.
	/// </remarks>
	private async Task<bool> IsDuplicateAsync(
		string tenantId, string messageId, string handlerType, CancellationToken cancellationToken)
	{
		if (_deduplicationStore is null)
		{
			return false;
		}

		var identity = DeduplicationIdentity(tenantId, messageId, handlerType);
		var isDuplicate = await _deduplicationStore.ContainsAsync(identity, cancellationToken).ConfigureAwait(false);
		if (isDuplicate)
		{
			LogDuplicateDetected(messageId);
		}

		return isDuplicate;
	}

	/// <summary>
	/// Marks a message as processed in the deduplication store (if configured).
	/// </summary>
	private async Task MarkDeduplicatedAsync(
		string tenantId, string messageId, string handlerType, CancellationToken cancellationToken)
	{
		if (_deduplicationStore is not null)
		{
			var identity = DeduplicationIdentity(tenantId, messageId, handlerType);
			await _deduplicationStore.AddAsync(identity, null, cancellationToken).ConfigureAwait(false);
		}
	}

	[RequiresUnreferencedCode("Uses DeserializeAsync with runtime type resolution from MessageTypeRegistry")]
	private async Task<int> ProcessBatchParallelAsync(InboxWorkItem[] batch, CancellationToken cancellationToken)
	{
		var stopwatch = ValueStopwatch.StartNew();

		// Every store write for an entry now happens INSIDE that entry's own tenant scope, in the same
		// lambda invocation that dispatched it. Collecting outcomes into bags and draining them after the
		// loop put every mark outside the scope its dispatch ran under: on a multi-tenant host the ambient
		// tenant was unresolved by then, the store failed closed, and the batch was discarded with the
		// handlers already run -- on every pass. Keeping the mark next to the dispatch makes that
		// structural rather than a rule someone has to remember.
		var (successful, failed) = await Batching.ProcessBatchAsync(
			batch,
			async (workItem, ct) =>
			{
				var message = workItem.Message;
				var storeMessageId = workItem.MessageId;
				var handlerType = workItem.HandlerType;

				// The entry's tenant, read back off its row, so it goes through the total store-read
				// conversion. A raw null CLEARS the ambient, and a cleared ambient means "no tenant was
				// established" -- which a multi-tenant store fails closed on. An untenanted row is a
				// different state and binds the reserved untenanted term.
				//
				// Bound ONCE and then both opened as the ambient scope and passed explicitly to the
				// administrative mark below. Deriving it twice is what would let the scope a handler ran
				// under and the partition a mark addressed drift apart, and the drain is precisely where
				// that can happen: the read that produced this batch spans every tenant.
				var entryPartition = KeyedTenantPartition.FromStoredValue(message.TenantId);
				using var tenantScope = TenantContextHolder.BeginStoredScope(entryPartition.TenantId);

				// THE DRAIN'S CROSS-INSTANCE FENCE.
				//
				// The read that produced this batch is a plain query: it took no term on these rows, so two
				// concurrently running processors hold the same entry here. The lease acquisition below is
				// what separates them, and it is the ONLY thing that does -- a single atomic compare-and-set
				// inside the store, using that provider's lease clock. Exactly one caller moves the
				// entry Failed -> Processing and receives a term; every other caller receives null and must
				// leave the entry alone. Neither a registration lifetime nor the in-process set above can
				// substitute for it: both fence one container and this race crosses hosts.
				//
				// A store that does not declare the lease protocol leaves the drain unfenced, and the
				// exclusive entry-lifecycle access obligation is what covers it. That is a real, documented gap --
				// not something this method may paper over by pretending it claimed the entry.
				LeaseToken? lease = null;
				InboxRetryLease? retryLease = null;

				if (_leasedStore is not null)
				{
					// Inventory is only a candidate list. The admission mutation must recheck the current
					// recovery disposition and floor, and return the count from the same granted ownership term.
					var lastAttemptBefore = DateTimeOffset.UtcNow - _backoffCalculator.CalculateDelay(1);
					retryLease = await _leasedStore
						.TryAcquireRecoveryLeaseAsync(storeMessageId, handlerType, _options.BatchTuning.BatchProcessingTimeout,
							lastAttemptBefore, ct)
						.ConfigureAwait(false);
					lease = retryLease?.Token;

					if (lease is null)
					{
						// Ownership, status, count or timing changed since inventory, or the entry vanished.
						// The current entry was not admitted; this worker must leave it untouched.
						LogDrainEntryHeldElsewhere(storeMessageId, handlerType);
						return;
					}
				}

				if (await IsDuplicateAsync(
						entryPartition.TenantId, message.ExternalMessageId, handlerType, ct).ConfigureAwait(false))
				{
					using var finalization = new CancellationTokenSource(_options.BatchTuning.BatchProcessingTimeout);
					await FinalizeProcessedAsync(storeMessageId, handlerType, lease, finalization.Token).ConfigureAwait(false);
					return;
				}

				var recordedFailures = retryLease?.RetryCount ?? message.Attempts;
				if (recordedFailures >= _options.MaxAttempts)
				{
					// No handler invocation and no additional failure are invented for exhausted work.
					// Branch before +1 (including int.MaxValue) and before any handler circuit breaker.
					await RouteToDeadLetterQueueAsync(
						storeMessageId, handlerType, message, retryLease, recordedFailures, false,
						DeadLetterReason.MaxRetriesExceeded, null, ct).ConfigureAwait(false);
					return;
				}

				var attempt = checked(recordedFailures + 1);
				var circuitBreaker = _circuitBreakerRegistry.GetOrCreate(message.MessageType);

				// Circuit breaker open is a TRANSIENT short-circuit, not a delivery failure: the message
				// never reached the handler, so it must not consume an attempt.
				if (circuitBreaker.State == CircuitState.Open)
				{
					LogCircuitBreakerOpen(message.MessageType, message.ExternalMessageId);
					await LeaveForRetryWithoutConsumingAnAttemptAsync(
						entryPartition, storeMessageId, handlerType, message.Attempts, ct).ConfigureAwait(false);

					return;
				}

				// THE DISPATCH IS WHAT THIS try/catch COVERS, AND NOTHING ELSE. Finalization sits after it,
				// outside, because a fault while RECORDING an outcome is not a delivery failure. Caught here it
				// was attributed to the handler, so a store blip on the processed-mark charged an attempt against
				// a message whose handler had SUCCEEDED, or dead-lettered it at the ceiling.
				//
				// The disposition is carried EXPLICITLY rather than inferred from the absence of an exception: a
				// Declined dispatch and a handler fault are different outcomes and must not be able to land in
				// one branch.
				InboxLeaseDisposition? disposition = null;
				ExceptionDispatchInfo? dispatchFault = null;

				try
				{
					// The breaker records the outcome -- success or failure -- inside ExecuteAsync. Recording
					// it again here would count every delivery failure twice, opening the circuit at half
					// the configured threshold and overriding the breaker's own decision about which
					// exceptions count.
					disposition = await circuitBreaker.ExecuteAsync(
						async token => await DispatchSingleMessageAsync(message, storeMessageId, handlerType, lease, token)
							.ConfigureAwait(false),
						ct).ConfigureAwait(false);
				}
				catch (CircuitBreakerOpenException)
				{
					// Circuit opened mid-dispatch: transient, same as the pre-check above.
					LogCircuitBreakerOpen(message.MessageType, message.ExternalMessageId);
					await LeaveForRetryWithoutConsumingAnAttemptAsync(
						entryPartition, storeMessageId, handlerType, message.Attempts, ct).ConfigureAwait(false);

					return;
				}
				// A CALLER CANCELLATION IS NOT A DELIVERY OUTCOME, AND RECORDING IT AS ONE RETIRES THE
				// MESSAGE. Without this clause a cancellation fell into the general catch below and was
				// treated as a dispatch fault: on the final attempt that routes the message to the
				// DEAD-LETTER QUEUE with DeadLetterReason.MaxRetriesExceeded, and otherwise writes a
				// delivery failure and consumes an attempt. A host shutting down therefore dead-lettered
				// a message that was never processed and never failed, under a reason that is untrue --
				// and repeated shutdowns could walk a message to the queue without one real failure.
				//
				// This is the guarantee stated in this subsystem's own ARCHITECTURE.md: caller
				// cancellation propagates WITHOUT recording a delivery failure. It is placed after the
				// CircuitBreakerOpenException clause deliberately, so a breaker that opens during a
				// shutdown still takes the better disposition above (left for retry, no attempt consumed)
				// rather than being rethrown here.
				//
				// The filter tests OUR token rather than the exception's type or its token payload: a
				// cancellation can arrive as an OperationCanceledException whose own token is unset, or
				// as a provider fault that is a cancellation in disguise, and neither is distinguishable
				// by type. Not recording an unrelated failure that happens to coincide with a shutdown is
				// the safe direction -- the message stays unprocessed and is redelivered.
				catch (Exception) when (ct.IsCancellationRequested)
				{
					throw;
				}
				catch (Exception ex)
				{
					// Captured, not handled here. The failure is recorded below -- outside this try -- and then
					// rethrown with its original stack intact, because Batching tracks a failed item by CATCHING
					// the exception, not by it escaping the batch.
					dispatchFault = ExceptionDispatchInfo.Capture(ex);
				}

				if (dispatchFault is null)
				{
					if (disposition == InboxLeaseDisposition.Declined)
					{
						// The inbox stage refused this dispatch -- a live lease on the entry is held elsewhere -- so
						// the handler did NOT run. Finalizing here would mark the entry processed on an invocation
						// that never happened, and MarkDeduplicatedAsync would additionally record the external id as
						// already handled, so a later redelivery of the same message would be finalized without
						// reaching a handler either: the message would be unrecoverable by retry, not merely lost
						// once. Both belong to whoever holds the live term.
						LogDrainEntryHeldElsewhere(storeMessageId, handlerType);
						return;
					}

					// ORDER MATTERS AND IS NOT ARBITRARY: every PREFIX of this sequence must leave the entry in a
					// state the drain will RE-SELECT, and only the FINAL write may make it terminal. The dedup
					// record is an ASSERTION -- "this external id was handled" -- so a stop between the two leaves
					// the next drain's duplicate check true and it finalizes WITHOUT re-invoking the handler.
					// Reversed, a stop would leave the entry Processed, which matches NEITHER arm of the drain's
					// read, with the dedup record never written and no later pass able to write it.
					// The handler's effects cannot be undone by cancelling the batch. Give both outcome writes
					// one independent, bounded cancellation window, including when the host has stopped.
					using var finalization = new CancellationTokenSource(_options.BatchTuning.BatchProcessingTimeout);
					await MarkDeduplicatedAsync(
						entryPartition.TenantId, message.ExternalMessageId, handlerType, finalization.Token)
						.ConfigureAwait(false);
					await FinalizeProcessedAsync(storeMessageId, handlerType, lease, finalization.Token).ConfigureAwait(false);

					return;
				}

				LogDispatchError(message.ExternalMessageId, _dispatcherId!, dispatchFault.SourceException);

				if (attempt >= _options.MaxAttempts)
				{
					await RouteToDeadLetterQueueAsync(
						storeMessageId, handlerType, message, retryLease, attempt, true, DeadLetterReason.MaxRetriesExceeded,
						dispatchFault.SourceException, ct).ConfigureAwait(false);
				}
				else
				{
					if (_deliveryGuaranteeOptions.EnableAutomaticRetry)
					{
						var backoffDelay = _backoffCalculator.CalculateDelay(attempt);
						LogRetryWithBackoff(message.ExternalMessageId, attempt, backoffDelay.TotalMilliseconds);
					}

					await FinalizeFailedAsync(
						storeMessageId, handlerType, retryLease, attempt, dispatchFault.SourceException.Message, ct)
						.ConfigureAwait(false);
				}

				// Keeps the item out of `successful`. Batching tracks a failed item by CATCHING this in its own
				// consumer loop, so nothing escapes the batch; going through ExceptionDispatchInfo preserves the
				// handler's original stack instead of restarting it from here.
				dispatchFault.Throw();
			},
			_options.Capacity.ParallelProcessingDegree,
			_options.BatchTuning.BatchProcessingTimeout,
			cancellationToken).ConfigureAwait(false);

		// Update dynamic batch size if enabled
		if (_batchSizeCalculator != null)
		{
			var successRate = batch.Length > 0 ? (double)successful.Count / batch.Length : 0;
			_batchSizeCalculator.RecordBatchResult(batch.Length, stopwatch.Elapsed, successRate);
		}

		// Record detailed metrics
		_batchMetrics.RecordBatchCompleted(
			batch.Length,
			successful.Count,
			failed.Count,
			stopwatch.Elapsed,
			_batchCompletionTags);

		return successful.Count;
	}

	/// <summary>
	/// Commits the terminal processed transition for an entry, under the entry's own composite key and,
	/// when the drain holds one, under the ownership term it acquired before dispatching.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <b>The processed mark is deliberately NOT fenced by the term, and that is what makes it correct.</b>
	/// <see cref="ILeasedInboxStore.CompleteAsync"/> states it: the handler's effects happened whoever holds
	/// the lease now, so the mark is recorded by whoever finishes -- including a caller whose lease lapsed and
	/// was reclaimed -- and it is never undone. The write clears the lease term, so a successor's later
	/// <see cref="ILeasedInboxStore.FailAsync"/> matches nothing and cannot take the mark back.
	/// </para>
	/// <para>
	/// The distinction that governs every write on this path: a <i>claim</i> states who may act next -- a
	/// failure, a release, a dead-letter mark -- and two claimants must not both win, so the store enforces
	/// the term. An <i>assertion</i> states what already happened, is monotone, and is true forever once the
	/// handler committed; two writers write the same value, so a term there could only LOSE the record.
	/// Fence claims; never fence assertions.
	/// </para>
	/// <para>
	/// <i>Superseded wording, recorded so a reader who absorbed it recognises it: "With a term in hand this
	/// goes through the fenced finalize, which the store applies only while that term is still current. A
	/// caller whose lease lapsed presents a term matching no row and is refused." That was false against the
	/// interface it describes, and it argued for the opposite of the correct repair -- fencing this write
	/// would lose the processed mark in exactly the case the mark exists for: handler committed, lease lapsed,
	/// finalize late.</i>
	/// </para>
	/// <para>
	/// Without a term -- a store that does not declare the lease protocol -- this is an unfenced write, safe
	/// only while the caller excludes competing operations on the entire entry lifecycle. That is the consumer obligation the package's architecture
	/// notes record against the drain's single-in-flight property.
	/// </para>
	/// </remarks>
	private async Task FinalizeProcessedAsync(
		string messageId, string handlerType, LeaseToken? lease, CancellationToken cancellationToken)
	{
		if (_leasedStore is not null && lease is { } term)
		{
			var finalized = await _leasedStore
				.CompleteAsync(messageId, handlerType, term, cancellationToken).ConfigureAwait(false);

			if (!finalized)
			{
				// CompleteAsync records Processed whoever holds the term, and reports true when the entry is
				// Processed now or already was; false means no entry exists for the key any more.
				LogDrainFinalizeNotRecorded(messageId, handlerType);
			}

			return;
		}

		await _inboxStore.MarkProcessedAsync(messageId, handlerType, cancellationToken).ConfigureAwait(false);
	}

	/// <summary>
	/// Records a delivery failure against an entry, consuming exactly one attempt.
	/// </summary>
	/// <remarks>
	/// A leased store atomically checks the admission receipt, increments its count and records any supported
	/// retry schedule. The unleased fallback requires exclusive access to the entire entry lifecycle.
	/// </remarks>
	private async Task FinalizeFailedAsync(
		string messageId, string handlerType, InboxRetryLease? lease, int attempt, string error, CancellationToken cancellationToken)
	{
		if (lease is { } receipt)
		{
			var supportsBackoffScheduling = _inboxStore is IInboxStoreCapabilities capabilities
				? capabilities.SupportsBackoffScheduling
				: _inboxStore is IBackoffSchedulableInboxStore;
			DateTimeOffset? nextAttemptAt = supportsBackoffScheduling
				? DateTimeOffset.UtcNow + _backoffCalculator.CalculateDelay(attempt)
				: null;
			if (!await _leasedStore!.FailRetryAsync(messageId, handlerType, receipt, error, nextAttemptAt, cancellationToken)
				.ConfigureAwait(false))
			{
				LogMarkFailedForRetryNotApplied(messageId, handlerType, "StaleLeaseOrRetryState");
			}

			return;
		}

		var outcome = await MarkFailedForRetryAsync(messageId, handlerType, attempt, cancellationToken)
			.ConfigureAwait(false);

		// Tested BY NAME rather than by excluding the refusals: any member added to the outcome later would
		// otherwise start life reading as a success here, which is how this check fails open.
		if (outcome != InboxMarkFailedOutcome.Applied)
		{
			LogMarkFailedForRetryNotApplied(messageId, handlerType, outcome.ToString());
		}
	}

	/// <summary>
	/// Leaves an entry re-admittable after a transient short-circuit, WITHOUT consuming an attempt.
	/// </summary>
	/// <remarks>
	/// An open circuit breaker means the handler never ran, so the message must not pay for a failure it did
	/// not cause. A leased entry is left untouched and becomes retryable when its lease expires. The
	/// unleased fallback with exclusive access to the entry lifecycle uses the administrative exact-count operation.
	/// </remarks>
	private async Task LeaveForRetryWithoutConsumingAnAttemptAsync(
		KeyedTenantPartition tenant,
		string messageId,
		string handlerType,
		int retryCount,
		CancellationToken cancellationToken)
	{
		if (_leasedStore is not null)
		{
			// There is no known handler outcome. An unfenced administrative write here could release a
			// successor's lease or replace its count. Expiry supplies liveness without inventing an attempt.
			return;
		}

		var admin = (IInboxStoreAdmin)_inboxStore;

		// The partition is passed, not resolved. The entry came off an estate-wide read, so the only
		// partition that can be right is the one carried on the entry itself; a store re-deriving it from
		// whatever is ambient would address a different population, and until this parameter existed
		// nothing in the call said which.
		var outcome = await admin.MarkFailedAsync(
				tenant, messageId, handlerType, ErrorConstants.ProcessingFailedRetryAttempt, retryCount, cancellationToken)
			.ConfigureAwait(false);

		// Tested BY NAME rather than by excluding the refusals: any member added to the outcome later
		// would otherwise start life reading as a success here, which is how this check fails open.
		if (outcome != InboxMarkFailedOutcome.Applied)
		{
			// The store declined, and it can now say so. Before it could, this drain believed every
			// short-circuit had been parked for retry -- including the ones the store never wrote.
			LogDrainLeaveForRetryNotApplied(messageId, handlerType, outcome.ToString());
		}
	}

	private Task<InboxMarkFailedOutcome> MarkFailedForRetryAsync(string messageId, string handlerType, int attempt, CancellationToken cancellationToken)
	{
		// If the store persists a per-entry next-attempt time, record now + CalculateDelay(attempt) so the
		// re-admission claim honors exponential backoff (the PRIMARY throttle). Stores that don't support it
		// fall back to the plain failed status (fail-open) and rely on the processor's small always-on
		// fail-safe floor (ReadRetryableEntriesAsync) to avoid a tight loop.
		//
		// Probed via the EFFECTIVE capability so a decorator that declares IBackoffSchedulableInboxStore in
		// order to forward it -- but wraps an inner store that cannot schedule -- is not selected here. A type
		// check ALONE was never sufficient: such a decorator satisfies it, forwards nothing, and performs THIS
		// fallback silently on the processor's behalf. The fail-open is documented as the processor's, taken
		// having observed the store is not schedulable; absorbed inside a decorator it is unobservable, and a
		// host cannot tell an honestly-unthrottled store from one whose backoff is being quietly discarded.
		var supportsBackoffScheduling = _inboxStore is IInboxStoreCapabilities backoffCapabilities
			? backoffCapabilities.SupportsBackoffScheduling
			: _inboxStore is IBackoffSchedulableInboxStore;

		if (supportsBackoffScheduling && _inboxStore is IBackoffSchedulableInboxStore schedulable)
		{
			var nextAttemptAt = DateTimeOffset.UtcNow + _backoffCalculator.CalculateDelay(attempt);
			return schedulable.MarkFailedWithBackoffAsync(
				messageId, handlerType, ErrorConstants.ProcessingFailedRetryAttempt, attempt, nextAttemptAt, cancellationToken).AsTask();
		}

		return _inboxStore.MarkFailedAsync(
			messageId, handlerType, ErrorConstants.ProcessingFailedRetryAttempt, cancellationToken).AsTask();
	}

	[RequiresUnreferencedCode("Uses DeserializeAsync with runtime type resolution from MessageTypeRegistry")]
	[UnconditionalSuppressMessage(
		"AOT",
		"IL3050:Using RequiresDynamicCode member in AOT",
		Justification = "Inbox dispatch uses runtime deserialization for stored message payloads.")]
	private async Task<InboxLeaseDisposition> DispatchSingleMessageAsync(
		IInboxMessage message,
		string storeMessageId,
		string handlerType,
		LeaseToken? lease,
		CancellationToken cancellationToken)
	{
		LogDispatchingMessage(message.ExternalMessageId, _dispatcherId!);
		var disposition = await DispatchAsync(message, storeMessageId, handlerType, lease, cancellationToken)
			.ConfigureAwait(false);

		if (disposition != InboxLeaseDisposition.Declined)
		{
			LogDispatchSuccess(message.ExternalMessageId, _dispatcherId!);
		}

		return disposition;
	}

	[RequiresUnreferencedCode("Uses DeserializeFromUtf8 with runtime type resolution from MessageTypeRegistry")]
	[RequiresDynamicCode("Calls Excalibur.Dispatch.Serialization.DispatchJsonSerializer.DeserializeFromUtf8(ReadOnlySpan<Byte>, Type)")]
	private async Task<InboxLeaseDisposition> DispatchAsync(
		IInboxMessage storedMessage,
		string storeMessageId,
		string handlerType,
		LeaseToken? lease,
		CancellationToken cancellationToken)
	{
		if (!MessageTypeRegistry.TryGetType(storedMessage.MessageType, out var type))
		{
			throw new TypeLoadException($"{ErrorConstants.TypeNotFoundInRegistry}: {storedMessage.MessageType}");
		}

		// Read the stored payload back through the serializer that wrote it, mirroring the outbox drain.
		object? deserializedBody;
		try
		{
			deserializedBody = DeserializePayload(storedMessage.MessageBody, type);
		}
		catch (Exception ex) when (ex is JsonException or SerializationException)
		{
			// Name what the bytes are and which reader was applied, rather than letting a bare parse error
			// consume the retry budget with nothing to diagnose from.
			throw new InvalidOperationException(
				$"{ErrorConstants.CouldNotDeserializeAsDispatchMessage}: {storedMessage.MessageType}. "
				+ $"{DescribeUnreadablePayload(storedMessage.MessageBody)}",
				ex);
		}

		if (deserializedBody is not IDispatchMessage dispatchMessage)
		{
			throw new InvalidOperationException(
				$"{ErrorConstants.CouldNotDeserializeAsDispatchMessage}: {storedMessage.MessageType}");
		}

		var deserializedMetadata =
			await _serializer.DeserializeAsync(storedMessage.MessageMetadata, typeof(DeliveryMetadata)).ConfigureAwait(false);
		if (deserializedMetadata is not DeliveryMetadata meta)
		{
			throw new InvalidOperationException(
				$"{ErrorConstants.FailedToDeserializeMessageMetadata}: {storedMessage.ExternalMessageId}");
		}

		await using var scope = _serviceProvider.CreateAsyncScope();
		// Seed the context directly from the strongly-typed metadata — no per-message dictionary alloc.
		var context = DispatchContextInitializer.CreateFromMetadata(meta);
		context.MessageId = storedMessage.ExternalMessageId;

		// ExternalId IS DELIBERATELY NOT SET HERE, AND NULL IS THE HONEST ANSWER.
		//
		// This line used to assign storedMessage.ExternalMessageId -- the same per-message value as MessageId
		// above -- into IMessageIdentityFeature.ExternalId, which the contract documents as 'an external
		// identifier for correlation with external systems'. Every neighbour in that feature is the same class
		// of thing: TenantId, SessionId 'for message grouping and ordering', WorkflowId 'for saga
		// orchestration'. So the member meant a conversation handle on every other write path in the framework
		// and a unique message id on this one, carrying no provenance for a reader to tell which.
		//
		// That ambiguity already cost something: an independent review recommended keying inbox deduplication
		// on this member, which would have deduplicated two unrelated messages that happened to share an order
		// number -- silently dropping one.
		//
		// The per-message identity's home is MessageId, on the line above. The consumer's own correlation key
		// cannot be supplied here because the relay metadata this drain reads does not carry one -- a real gap,
		// filed separately rather than claimed fixed. Leaving it unset says 'not known on this path' instead of
		// asserting a value of the wrong class, which is the only honest option available today.

		// Present the claim this drain already holds on the entry. Without it the inbox stage asks the store
		// for a lease this caller is already holding, is refused, treats the holder as a competitor, and skips
		// the handler while still reporting a completion.
		var claim = context.GetOrCreateInboxLeaseFeature();
		claim.MessageId = storeMessageId;
		claim.HandlerType = handlerType;
		claim.Lease = lease;

		var dispatcher = scope.ServiceProvider.GetRequiredService<IDispatcher>();
		var result = await dispatcher.DispatchAsync(dispatchMessage, context, cancellationToken).ConfigureAwait(false);

		// A refusal is read BEFORE the outcome. The inbox stage reports an entry held by another processor as a
		// failed result so that a transport does not acknowledge it, but no handler ran on this dispatch, so it
		// must not be charged as a delivery failure here: the holder owns the entry and its attempt accounting.
		if (claim.Disposition == InboxLeaseDisposition.Declined)
		{
			return InboxLeaseDisposition.Declined;
		}

		// Check if the dispatch was successful
		if (result is { Succeeded: false })
		{
			var errorMessage = result.ErrorMessage ?? ErrorConstants.MessageDispatchFailed;
			throw new InvalidOperationException(errorMessage);
		}

		// A refusal and a completion both surface as a succeeded dispatch, so the caller cannot tell them
		// apart from the result alone. The stage records which one happened on the context this method owns.
		return claim.Disposition;
	}

	/// <summary>
	/// Routes a failed message to the dead letter queue.
	/// </summary>
	private async Task RouteToDeadLetterQueueAsync(
		string storeMessageId,
		string handlerType,
		IInboxMessage message,
		InboxRetryLease? lease,
		int attempt,
		bool recordFailure,
		DeadLetterReason reason,
		Exception? exception,
		CancellationToken cancellationToken)
	{
		var expectedRetryCount = lease?.RetryCount ?? message.Attempts;
		message.Attempts = attempt;
		var reasonText = reason switch
		{
			DeadLetterReason.MaxRetriesExceeded => "Max retries exceeded",
			DeadLetterReason.CircuitBreakerOpen => "Circuit breaker open",
			DeadLetterReason.MessageExpired => "Message expired",
			DeadLetterReason.DeserializationFailed => "Deserialization failed",
			DeadLetterReason.HandlerNotFound => "Handler not found",
			DeadLetterReason.ValidationFailed => "Validation failed",
			DeadLetterReason.UnhandledException => "Unhandled exception",
			DeadLetterReason.PoisonMessage => "Poison message",
			_ => reason.ToString()
		};

		if (_deadLetterQueue is NullDeadLetterQueue)
		{
			LogMessageDiscardedNoDlq(message.ExternalMessageId, reasonText);
		}
		else
		{
			LogMessageRoutedToDlq(message.ExternalMessageId, reasonText);

			var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
			{
				["MessageType"] = message.MessageType,
				["DispatcherId"] = _dispatcherId ?? string.Empty,
				["Attempts"] = attempt.ToString(CultureInfo.InvariantCulture),
				["ReceivedAt"] = message.ReceivedAt.ToString("O", CultureInfo.InvariantCulture),
			};

			_ = await _deadLetterQueue.EnqueueAsync(
				message,
				reason,
				cancellationToken,
				exception,
				metadata).ConfigureAwait(false);
		}

		// Only acknowledgement or an explicit discard permits exclusion from background recovery.
		// An exception above leaves the receipt unsettled and replayable after expiry. When this was a
		// just-failed final handler attempt, that invocation has not yet charged the stored count; both
		// handler and publication may repeat. MaxAttempts bounds recorded failures, not executions across
		// ambiguous storage or acknowledgement outcomes.
		var outcomeMessage = _deadLetterQueue is NullDeadLetterQueue
			? $"DISCARDED (no DLQ): {reasonText}"
			: $"Moved to DLQ: {reasonText}";
		var disposition = _deadLetterQueue is NullDeadLetterQueue
			? InboxRecoveryDisposition.Discarded
			: InboxRecoveryDisposition.DeadLetterAcknowledged;
		if (lease is { } receipt)
		{
			if (!await _leasedStore!.RecordRecoveryDispositionAsync(
					storeMessageId, handlerType, receipt, disposition, recordFailure, outcomeMessage, cancellationToken)
				.ConfigureAwait(false))
			{
				LogDeadLetterMarkFailedNotApplied(storeMessageId, handlerType, "StaleLeaseOrRetryState");
			}

			return;
		}

		// Without a lease the caller must exclude competing operations on the WHOLE entry lifecycle,
		// including inbound/admin writers and deletion/recreation. One drain alone does not fence ABA.
		var deadLetterOutcome = await ((IInboxStoreAdmin)_inboxStore).RecordRecoveryDispositionAsync(
			KeyedTenantPartition.FromStoredValue(message.TenantId), storeMessageId, handlerType,
			expectedRetryCount, disposition, recordFailure, outcomeMessage, cancellationToken).ConfigureAwait(false);

		// A refused write leaves recovery visible; acknowledgement may repeat on a later eligible pass.
		if (!deadLetterOutcome)
		{
			LogDeadLetterMarkFailedNotApplied(storeMessageId, handlerType, deadLetterOutcome.ToString());
		}
	}

	/// <summary>
	/// A drained inbox entry paired with the composite key the store holds it under.
	/// </summary>
	/// <remarks>
	/// The converted <see cref="IInboxMessage"/> cannot identify its own row: it carries the message type
	/// (the short type name) rather than the handler type (the fully qualified name), and on the envelope
	/// path its <c>ExternalMessageId</c> is read back out of the payload. Every store keys an entry by
	/// <c>(MessageId, HandlerType)</c>, so the finalize and retry marks must use the entry's own key,
	/// carried here from the <see cref="InboxEntry"/> the producer read.
	/// </remarks>
	/// <param name="Message">The message handed to the dispatch pipeline.</param>
	/// <param name="MessageId">The entry's message identifier, as the store is keyed.</param>
	/// <param name="HandlerType">The entry's handler type, as the store is keyed.</param>
	private sealed record InboxWorkItem(InboxMessage Message, string MessageId, string HandlerType);

	// Source-generated logging methods
	[LoggerMessage(OutboxEventId.InboxNoRecord, LogLevel.Information,
		"No inbox record found. Dispatcher {DispatcherId} idle and producer exiting.")]
	private partial void LogNoInboxRecord(string dispatcherId);

	[LoggerMessage(OutboxEventId.InboxEnqueuingBatch, LogLevel.Information, "Enqueuing {BatchSize} inbox records")]
	private partial void LogEnqueuingBatch(int batchSize);

	[LoggerMessage(OutboxEventId.InboxProducerCanceled, LogLevel.Debug, "Inbox producer canceled.")]
	private partial void LogProducerCanceled();

	[LoggerMessage(OutboxEventId.InboxProducerError, LogLevel.Error, "Error in Inbox ProducerLoopAsync")]
	private partial void LogProducerError(Exception ex);

	[LoggerMessage(OutboxEventId.InboxProducerCompleted, LogLevel.Information,
		"Inbox Producer has completed execution. Channel marked as complete.")]
	private partial void LogProducerCompleted();

	[LoggerMessage(OutboxEventId.InboxConsumerDisposalRequested, LogLevel.Warning,
		"ConsumerLoopAsync: disposal requested, exit Excalibur.Data.")]
	private partial void LogConsumerDisposalRequested();

	[LoggerMessage(OutboxEventId.InboxConsumerExiting, LogLevel.Information, "No more Inbox records. Consumer is exiting.")]
	private partial void LogConsumerExiting();

	[LoggerMessage(OutboxEventId.InboxConsumerCanceled, LogLevel.Debug, "Consumer canceled normally.")]
	private partial void LogConsumerCanceled();

	[LoggerMessage(OutboxEventId.InboxConsumerError, LogLevel.Error, "Error in ConsumerLoopAsync")]
	private partial void LogConsumerError(Exception ex);

	[LoggerMessage(OutboxEventId.InboxProcessingComplete, LogLevel.Information,
		"Completed Inbox processing, total events processed: {TotalEvents}")]
	private partial void LogProcessingComplete(int totalEvents);

	[LoggerMessage(OutboxEventId.InboxDispatchingMessage, LogLevel.Information,
		"Dispatching Inbox message with MessageId {MessageId} from dispatcher {DispatcherId}")]
	private partial void LogDispatchingMessage(string messageId, string dispatcherId);

	[LoggerMessage(OutboxEventId.InboxDispatchSuccess, LogLevel.Information,
		"Successfully dispatched Inbox message with MessageId {MessageId} from dispatcher {DispatcherId}")]
	private partial void LogDispatchSuccess(string messageId, string dispatcherId);

	[LoggerMessage(OutboxEventId.InboxDispatchError, LogLevel.Error,
		"Error dispatching Inbox message with MessageId {MessageId} from dispatcher {DispatcherId}")]
	private partial void LogDispatchError(string messageId, string dispatcherId, Exception ex);

	[LoggerMessage(OutboxEventId.InboxDisposingResources, LogLevel.Information, "Disposing InboxProcessor resources")]
	private partial void LogDisposingResources();

	[LoggerMessage(OutboxEventId.InboxConsumerNotCompleted, LogLevel.Warning, "Consumer task has not completed during disposal")]
	private partial void LogConsumerNotCompleted();

	[LoggerMessage(OutboxEventId.InboxConsumerTimeout, LogLevel.Error, "Timeout waiting for consumer task to complete during disposal")]
	private partial void LogConsumerTimeout(Exception ex);

	[LoggerMessage(OutboxEventId.InboxDisposeError, LogLevel.Error, "Error occurred during InboxProcessor disposal")]
	private partial void LogDisposeError(Exception ex);

	[LoggerMessage(OutboxEventId.InboxMessageRoutedToDlq, LogLevel.Warning,
		"Inbox message {MessageId} routed to dead letter queue: {Reason}")]
	private partial void LogMessageRoutedToDlq(string messageId, string reason);

	[LoggerMessage(OutboxEventId.InboxCircuitBreakerOpen, LogLevel.Warning,
		"Circuit breaker open for message type {MessageType}, inbox message {MessageId} left for retry (not dead-lettered)")]
	private partial void LogCircuitBreakerOpen(string messageType, string messageId);

	[LoggerMessage(OutboxEventId.InboxRetryWithBackoff, LogLevel.Debug,
		"Inbox message {MessageId} retry attempt {Attempt}, backoff delay {DelayMs}ms")]
	private partial void LogRetryWithBackoff(string messageId, int attempt, double delayMs);

	[LoggerMessage(OutboxEventId.InboxDuplicateDetected, LogLevel.Information,
		"Duplicate inbox message {MessageId} detected by deduplication store, skipping")]
	private partial void LogDuplicateDetected(string messageId);

	[LoggerMessage(OutboxEventId.InboxDrainEntryHeldElsewhere, LogLevel.Debug,
		"Retry drain skipped inbox entry {MessageId}/{HandlerType}: the entry was not admitted for this dispatch")]
	private partial void LogDrainEntryHeldElsewhere(string messageId, string handlerType);

	[LoggerMessage(OutboxEventId.InboxDrainFinalizeLostTerm, LogLevel.Debug,
		"Retry drain did not record the outcome for inbox entry {MessageId}/{HandlerType}: no entry exists for the key any more. The handler already ran and its effect stands.")]
	private partial void LogDrainFinalizeNotRecorded(string messageId, string handlerType);

	[LoggerMessage(OutboxEventId.InboxMarkFailedForRetryNotApplied, LogLevel.Warning,
		"Could not record a failed attempt for inbox entry {MessageId}/{HandlerType}: the store reported {Outcome}. The attempt was NOT counted, so this entry will not back off as scheduled -- it is either already finalized by another worker or absent from the tenant partition the entry named.")]
	private partial void LogMarkFailedForRetryNotApplied(string messageId, string handlerType, string outcome);

	[LoggerMessage(OutboxEventId.InboxDeadLetterMarkFailedNotApplied, LogLevel.Warning,
		"Inbox entry {MessageId}/{HandlerType} was routed to the dead-letter disposition but the store refused the terminal mark: it reported {Outcome}. The dead-letter side effect has already happened, so the entry and the queue now disagree.")]
	private partial void LogDeadLetterMarkFailedNotApplied(string messageId, string handlerType, string outcome);

	[LoggerMessage(OutboxEventId.InboxDrainLeaveForRetryNotApplied, LogLevel.Warning,
		"Retry drain could not park inbox entry {MessageId}/{HandlerType} for retry after a transient short-circuit: the store reported {Outcome}. The entry was NOT left in the failed state by this cycle -- it is either already finalized or absent from the tenant partition the entry named.")]
	private partial void LogDrainLeaveForRetryNotApplied(string messageId, string handlerType, string outcome);

	[LoggerMessage(OutboxEventId.InboxDeadLetterQueueNotConfigured, LogLevel.Warning,
		"NullDeadLetterQueue was explicitly selected. Failed inbox messages routed to dead letter will be discarded. Register a retaining IDeadLetterQueue implementation to preserve them for investigation.")]
	private partial void LogDeadLetterQueueNotConfigured();


	[LoggerMessage(OutboxEventId.InboxMessageDiscardedNoDlq, LogLevel.Error,
		"INBOX MESSAGE LOST: Message {MessageId} failed ({Reason}) but no dead letter queue is configured. Message has been discarded permanently. Register an IDeadLetterQueue to prevent message loss.")]
	private partial void LogMessageDiscardedNoDlq(string messageId, string reason);
}
