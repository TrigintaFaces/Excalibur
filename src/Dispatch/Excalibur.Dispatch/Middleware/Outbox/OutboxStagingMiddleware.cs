// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;

using Excalibur.Dispatch.Diagnostics;
using Excalibur.Dispatch.Features;
using Excalibur.Dispatch.Options.Middleware;
using Excalibur.Dispatch.Outbox;
using Excalibur.Dispatch.Serialization;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Excalibur.Dispatch.Middleware.Outbox;

/// <summary>
/// Middleware responsible for staging outbound messages in an outbox for reliable,
/// eventually-consistent message publishing.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Important:</strong> This middleware runs at <see cref="DispatchMiddlewareStage.PostProcessing"/>
/// which executes <em>after</em> the handler and any wrapping transaction have completed.
/// Outbox messages are therefore staged in a <strong>separate operation</strong> from the
/// business state change. If the process crashes between the transaction commit and
/// outbox staging, messages may be lost. This is an <strong>eventually-consistent</strong>
/// outbox, not a transactional outbox.
/// </para>
/// <para>
/// For true <strong>Transactional Outbox</strong> guarantees (atomic commit of business
/// data + outbox messages), the handler must stage messages directly within its own
/// transaction scope -- for example via <c>ITransactionalOutboxWriter.StageMessageAsync</c> or
/// by writing outbox entries within the same <c>IUnitOfWork</c>. The middleware approach
/// is suitable when eventual consistency is acceptable or when the transport itself
/// provides delivery guarantees.
/// </para>
/// <para>
/// <strong>Exception:</strong> when a relational inbox has handed this dispatch its transaction and the outbox
/// store offers <see cref="ITransactionalOutboxPreparer"/>, the messages are staged through that transaction,
/// so the inbox's processed mark and the outbox rows commit together. A store on a different database refuses
/// the transaction and the dispatch fails; a store without the capability stages in its own commit and logs a
/// warning.
/// </para>
/// <para>
/// Staged messages are published by a background service that polls the outbox and marks
/// messages as sent after successful delivery.
/// </para>
/// </remarks>
public sealed partial class OutboxStagingMiddleware : IDispatchMiddleware
{
	private static readonly Func<ILogger, string, bool, IDisposable?> OutboxStagingLogScope =
		LoggerMessage.DefineScope<string, bool>(
			"MessageType:{MessageType} OutboxEnabled:{OutboxEnabled}");

	private readonly OutboxStagingOptions _options;
	private readonly IOutboxStore? _outboxStore;
	private readonly DispatchJsonSerializer _serializer;

	private readonly ILogger<OutboxStagingMiddleware> _logger;

	/// <summary>
	/// Initializes a new instance of the <see cref="OutboxStagingMiddleware"/> class.
	/// </summary>
	/// <param name="options"> Configuration options for outbox staging. </param>
	/// <param name="outboxStore"> Store for managing outbox operations. </param>
	/// <param name="serializer"> The configured serializer used to write payloads symmetrically with the read path. </param>
	/// <param name="logger"> Logger for diagnostic information. </param>
	public OutboxStagingMiddleware(
		IOptions<OutboxStagingOptions> options,
		IOutboxStore? outboxStore,
		DispatchJsonSerializer serializer,
		ILogger<OutboxStagingMiddleware> logger)
	{
		ArgumentNullException.ThrowIfNull(options);
		ArgumentNullException.ThrowIfNull(serializer);
		ArgumentNullException.ThrowIfNull(logger);

		_options = options.Value;
		_outboxStore = outboxStore;
		_serializer = serializer;
		_logger = logger;

		// NO STORE CHECK HERE, DELIBERATELY. This middleware is seated two different ways and the
		// constructor cannot tell them apart: a host that called UseOutbox() asked for staging and a
		// missing store is a misconfiguration, while a host that merely took the default pipeline never
		// asked and a missing store simply means it has no outbox. Throwing here punished the second
		// population for the first one's mistake, and it threw on the first dispatch of each scope rather
		// than at startup, so even the population it was aimed at learned too late.
		//
		// OutboxStagingWiringValidator now carries the check, registered by UseOutbox() alone, and refuses
		// to START. When no store is present this middleware stays inert -- see the guard in InvokeAsync.
	}

	/// <summary>
	/// Builds the middleware from the container, taking the non-keyed store or, when only the keyed
	/// <c>"default"</c> store is registered (as <c>AddOutbox&lt;TStore&gt;()</c> does), that one.
	/// </summary>
	internal static OutboxStagingMiddleware Create(IServiceProvider serviceProvider) => new(
		serviceProvider.GetRequiredService<IOptions<OutboxStagingOptions>>(),
		ResolveStore(serviceProvider),
		serviceProvider.GetRequiredService<DispatchJsonSerializer>(),
		serviceProvider.GetRequiredService<ILogger<OutboxStagingMiddleware>>());

	/// <summary>The store staging writes to: the non-keyed store, else the keyed <c>"default"</c> one.</summary>
	internal static IOutboxStore? ResolveStore(IServiceProvider serviceProvider) =>
		serviceProvider.GetService<IOutboxStore>() ?? serviceProvider.GetKeyedService<IOutboxStore>("default");

	/// <inheritdoc />
	public DispatchMiddlewareStage? Stage => DispatchMiddlewareStage.PostProcessing;

	/// <inheritdoc />
	public MessageKinds ApplicableMessageKinds => MessageKinds.All;

	/// <inheritdoc />
	[UnconditionalSuppressMessage(
		"AOT",
		"IL2026:Members annotated with 'RequiresUnreferencedCodeAttribute' require dynamic access otherwise can break functionality when trimming application code",
		Justification = "Outbox staging uses runtime message serialization for legacy compatibility.")]
	[UnconditionalSuppressMessage(
		"AOT",
		"IL3050:Calling members annotated with 'RequiresDynamicCodeAttribute' may break functionality when AOT compiling.",
		Justification = "Outbox staging uses runtime message serialization for legacy compatibility.")]
	public async ValueTask<IMessageResult> InvokeAsync(
		IDispatchMessage message,
		IMessageContext context,
		DispatchRequestDelegate nextDelegate,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(message);
		ArgumentNullException.ThrowIfNull(context);
		ArgumentNullException.ThrowIfNull(nextDelegate);

		// Skip outbox staging if disabled
		// An absent store is inert, not fatal: a default-pipeline host that never registered an outbox
		// passes straight through. Creating an OutboxContext here would be worse than throwing -- a handler
		// would stage into a context nothing drains, and the messages would be silently discarded. The loud
		// failure for a host that DID ask for the outbox happens at startup, in the wiring validator.
		if (!_options.Enabled || _outboxStore is null)
		{
			return await nextDelegate(message, context, cancellationToken).ConfigureAwait(false);
		}

		// Set up outbox context for downstream middleware and handlers
		var outboxContext = CreateOutboxContext(message, context);
		SetOutboxContext(context, outboxContext);

		// Set up logging scope
		using var logScope = CreateOutboxLoggingScope(message);

		// Set up OpenTelemetry activity tags
		SetOutboxActivityTags(message);

		LogProcessingWithOutboxEnabled(message.GetType().Name);

		try
		{
			// Continue pipeline execution with outbox context available
			var result = await nextDelegate(message, context, cancellationToken).ConfigureAwait(false);

			// Stage any outbound messages that were added during processing
			if (result.Succeeded && _outboxStore != null)
			{
				await StageOutboundMessagesWithStoreAsync(outboxContext, context, cancellationToken).ConfigureAwait(false);
			}

			LogOutboxStagingCompleted(message.GetType().Name, outboxContext.OutboundMessages.Count);

			return result;
		}
		catch (Exception ex)
		{
			LogExceptionDuringOutboxStaging(message.GetType().Name, ex);
			throw;
		}
	}

	/// <summary>
	/// Gets a property value from the message context.
	/// </summary>
	private static string? GetPropertyValue(IMessageContext context, string propertyName)
	{
		var value = context.GetItem<object>(propertyName);
		return value?.ToString();
	}

	/// <summary>
	/// Sets outbox context in the message context for downstream access.
	/// </summary>
	private static void SetOutboxContext(IMessageContext context, OutboxContext outboxContext)
	{
		context.SetItem("OutboxContext", outboxContext);
		context.SetItem("OutboxEnabled", value: true);
	}

	/// <summary>
	/// Creates message headers for the outbox store.
	/// </summary>
	private static Dictionary<string, object> CreateMessageHeaders(
		OutboxContext outboxContext,
		string messageType,
		string? traceParent,
		string? traceState,
		string? baggage)
	{
		var headers = new Dictionary<string, object>(capacity: 8, comparer: StringComparer.Ordinal)
		{
			["MessageType"] = messageType,
			["SourceMessageType"] = outboxContext.SourceMessageType,
			["CreatedAt"] = DateTimeOffset.UtcNow,
		};

		if (outboxContext.CorrelationId != null)
		{
			headers["CorrelationId"] = outboxContext.CorrelationId;
		}

		if (outboxContext.CausationId != null)
		{
			headers["CausationId"] = outboxContext.CausationId;
		}

		if (outboxContext.TenantId != null)
		{
			headers["TenantId"] = outboxContext.TenantId;
		}

		// Persist the W3C traceparent so the staged envelope carries the producer trace
		// context, symmetric with the Correlation/Causation/Tenant capture above. Additive and only written
		// when present; caller-set precedence is already applied by the caller.
		if (!string.IsNullOrEmpty(traceParent))
		{
			headers["traceparent"] = traceParent;
		}

		// Persist the W3C tracestate symmetric with the traceparent capture above so the staged envelope
		// carries the producer's vendor trace state end-to-end (the consumer restores it via
		// the tracing middleware). Additive and only written when present; no tracestate => no header.
		if (!string.IsNullOrEmpty(traceState))
		{
			headers["tracestate"] = traceState;
		}

		// persist the W3C baggage so the staged envelope carries the producer's baggage
		// context, symmetric with the traceparent capture above. Additive and only written when present;
		// no baggage => no header.
		if (!string.IsNullOrEmpty(baggage))
		{
			headers["baggage"] = baggage;
		}

		return headers;
	}

	// Reconstructs the W3C "baggage" header from the in-context baggage items that DispatchContextInitializer
	// captures from the ambient Activity (keyed "baggage.{name}"). Returns null when no baggage is present so
	// no header is written (additive). Entries are ordered by key for a deterministic header value. Each member's
	// name and value are W3C percent-encoded so values containing the "," / "=" / "%" delimiters survive
	// the round-trip — MessageBusOutboxPublisher.RestoreBaggage percent-decodes them symmetrically on the hop.
	private static string? GetBaggageHeader(IMessageContext context)
	{
		const string prefix = "baggage.";

		var entries = context.Items
			.Where(static kvp => kvp.Key.StartsWith(prefix, StringComparison.Ordinal))
			.OrderBy(static kvp => kvp.Key, StringComparer.Ordinal)
			.Select(static kvp =>
				$"{Uri.EscapeDataString(kvp.Key[prefix.Length..])}={Uri.EscapeDataString(kvp.Value?.ToString() ?? string.Empty)}")
			.ToList();

		return entries.Count > 0 ? string.Join(',', entries) : null;
	}

	/// <summary>
	/// Sets OpenTelemetry activity tags for outbox tracing.
	/// </summary>
	private static void SetOutboxActivityTags(IDispatchMessage message)
	{
		var activity = Activity.Current;
		if (activity == null)
		{
			return;
		}

		_ = activity.SetTag("outbox.enabled", value: true);
		_ = activity.SetTag("outbox.message_type", message.GetType().Name);
	}

	/// <summary>
	/// Creates an outbox context for tracking outbound messages.
	/// </summary>
	private static OutboxContext CreateOutboxContext(IDispatchMessage message, IMessageContext context)
	{
		var correlationId = GetPropertyValue(context, "CorrelationId");
		var causationId = GetPropertyValue(context, "MessageId"); // Current message becomes causation for outbound
		var tenantId = GetPropertyValue(context, "TenantId");

		return new OutboxContext(
			correlationId,
			causationId,
			tenantId,
			message.GetType().Name);
	}

	/// <summary>
	/// Stages all outbound messages using the new IOutboxStore interface.
	/// </summary>
	[RequiresUnreferencedCode("Calls Excalibur.Dispatch.Middleware.OutboxStagingMiddleware.SerializeMessageToBytes(IDispatchMessage)")]
	[RequiresDynamicCode("Calls Excalibur.Dispatch.Middleware.OutboxStagingMiddleware.SerializeMessageToBytes(IDispatchMessage)")]
	private async Task StageOutboundMessagesWithStoreAsync(
		OutboxContext outboxContext,
		IMessageContext context,
		CancellationToken cancellationToken)
	{
		if (outboxContext.OutboundMessages.Count == 0)
		{
			LogNoOutboundMessagesToStage();
			return;
		}

		LogStagingOutboundMessagesWithStore(outboxContext.OutboundMessages.Count);

		// Capture the current W3C trace context once for this staging batch: the caller-set
		// traceparent takes precedence, falling back to the ambient Activity's id. Null when neither
		// is present, in which case no traceparent header is written.
		var traceParent = context.GetTraceParent() ?? Activity.Current?.Id;

		// Capture the current W3C tracestate once for this staging batch, symmetric with the traceparent
		// capture above: the injected context item (set by W3CTraceContextInjectionMiddleware) takes
		// precedence, falling back to the ambient Activity's tracestate. Null when neither is present, in
		// which case no tracestate header is written.
		var traceState = context.GetItem<string>("tracestate") ?? Activity.Current?.TraceStateString;

		// Capture the current baggage once for this staging batch, symmetric with the
		// traceparent capture above. Null when no baggage is present, in which case no baggage header is written.
		var baggage = GetBaggageHeader(context);

		// Inside a relational inbox's transaction, stage through that transaction so the inbox's processed mark
		// and these rows commit or roll back together. The preparer is resolved on the outer store so a payload
		// decorator (encryption) still applies, and a prepared write refuses a transaction on a different
		// server or database, so the two cannot silently split across databases.
		var inboxTransaction = (context.GetInboxTransactionScope() as SqlInboxTransactionScope)?.Transaction;
		ITransactionalOutboxPreparer? preparer = null;
		if (inboxTransaction is not null)
		{
			preparer = _outboxStore!.GetService(typeof(ITransactionalOutboxPreparer)) as ITransactionalOutboxPreparer;
			if (preparer is null)
			{
				LogInboxTransactionNotJoined(_outboxStore.GetType().Name);
			}
		}

		foreach (var outboundMessage in outboxContext.OutboundMessages)
		{
			try
			{
				// Create outbound message for new store interface
				var messageType = OutboxMessageTypeResolver.Register(outboundMessage.Message.GetType());
				var payload = SerializeMessageToBytes(outboundMessage.Message);
				var headers = CreateMessageHeaders(outboxContext, messageType, traceParent, traceState, baggage);

				var storeMessage = new OutboundMessage(
					messageType,
					payload,
					outboundMessage.Destination ?? "default",
					headers)
				{
					CorrelationId = outboxContext.CorrelationId,
					CausationId = outboxContext.CausationId,
					TenantId = outboxContext.TenantId,
					ScheduledAt = outboundMessage.ScheduledAt,
				};

				if (preparer is not null)
				{
					var write = await preparer.PrepareMessageAsync(storeMessage, cancellationToken).ConfigureAwait(false);
					await write.StageAsync(inboxTransaction!, cancellationToken).ConfigureAwait(false);
				}
				else
				{
					await _outboxStore!.StageMessageAsync(storeMessage, cancellationToken).ConfigureAwait(false);
				}

				LogStagedOutboundMessageWithStore(outboundMessage.Message.GetType().Name, storeMessage.Id);
			}
			catch (Exception ex)
			{
				LogFailedToStageWithStore(outboundMessage.Message.GetType().Name, ex);
				throw;
			}
		}

		// Each standalone stage above committed on its own, so the rows are visible now: wake an in-process drain
		// rather than leaving them for its next poll. One lookup per staging batch, never per message. Rows staged
		// in the inbox's transaction are not visible until it commits, so they are left for the next poll.
		if (preparer is null)
		{
			(context.RequestServices?.GetService(typeof(Excalibur.Dispatch.Outbox.OutboxDispatchSignal))
				as Excalibur.Dispatch.Outbox.OutboxDispatchSignal)?.Notify();
		}
	}

	/// <summary>
	/// Serializes a message to bytes for the new outbox store.
	/// </summary>
	/// <exception cref="InvalidOperationException"></exception>
	[RequiresUnreferencedCode("Calls System.Text.Json.JsonSerializer.Serialize(Object, Type, JsonSerializerOptions)")]
	[RequiresDynamicCode("Calls System.Text.Json.JsonSerializer.Serialize(Object, Type, JsonSerializerOptions)")]
	private byte[] SerializeMessageToBytes(IDispatchMessage message)
	{
		try
		{
			// Route the WRITE through the configured DispatchJsonSerializer so it shares the consumer's
			// naming policy, string-enum representation, custom converters, and AOT TypeInfoResolver with the
			// READ path (OutboxProcessor) — symmetric wire contract, no custom-converter drop, no AOT hole.
			using var result = _serializer.SerializeToPooledBuffer(message, message.GetType());
			return result.WrittenSpan.ToArray();
		}
		catch (Exception ex)
		{
			LogFailedToSerializeMessage(message.GetType().Name, ex);
			throw new InvalidOperationException(
				string.Format(
					CultureInfo.InvariantCulture,
					Resources.OutboxStagingMiddleware_FailedToSerializeMessage,
					message.GetType().Name),
				ex);
		}
	}

	/// <summary>
	/// Creates a logging scope with outbox context.
	/// </summary>
	private IDisposable? CreateOutboxLoggingScope(IDispatchMessage message)
	{
		return OutboxStagingLogScope(_logger, message.GetType().Name, true);
	}

	// Source-generated logging methods
	[LoggerMessage(MiddlewareEventId.OutboxMiddlewareExecuting, LogLevel.Debug,
		"Processing message {MessageType} with outbox staging enabled")]
	private partial void LogProcessingWithOutboxEnabled(string messageType);

	[LoggerMessage(MiddlewareEventId.OutboxStagingCompleted, LogLevel.Debug,
		"Outbox staging completed for message {MessageType} with {MessageCount} outbound messages")]
	private partial void LogOutboxStagingCompleted(string messageType, int messageCount);

	[LoggerMessage(MiddlewareEventId.OutboxStagingFailed, LogLevel.Error,
		"Exception occurred during outbox staging for message {MessageType}")]
	private partial void LogExceptionDuringOutboxStaging(string messageType, Exception ex);

	[LoggerMessage(MiddlewareEventId.OutboxStagingCompleted + 20, LogLevel.Debug,
		"No outbound messages to stage")]
	private partial void LogNoOutboundMessagesToStage();

	[LoggerMessage(MiddlewareEventId.MessageStagedInOutbox + 20, LogLevel.Debug,
		"Staging {MessageCount} outbound messages in outbox using store")]
	private partial void LogStagingOutboundMessagesWithStore(int messageCount);

	[LoggerMessage(MiddlewareEventId.MessageStagedInOutbox + 30, LogLevel.Debug,
		"Staged outbound message {MessageType} in outbox with ID {MessageId}")]
	private partial void LogStagedOutboundMessageWithStore(string messageType, string messageId);

	[LoggerMessage(MiddlewareEventId.OutboxStagingFailed + 20, LogLevel.Error,
		"Failed to stage outbound message {MessageType} in outbox store")]
	private partial void LogFailedToStageWithStore(string messageType, Exception ex);

	[LoggerMessage(MiddlewareEventId.OutboxStagingFailed + 41, LogLevel.Error,
		"Failed to serialize message {MessageType} for outbox")]
	private partial void LogFailedToSerializeMessage(string messageType, Exception ex);

	[LoggerMessage(MiddlewareEventId.MessageStagedInOutbox + 31, LogLevel.Warning,
		"Outbound messages are staged in a separate commit from the inbox transaction: the outbox store {OutboxStore} cannot join it. A crash between the two commits can lose or duplicate emitted messages; use an outbox store on the inbox's database that supports transactional preparation (SQL Server) for an atomic handled-and-emitted commit.")]
	private partial void LogInboxTransactionNotJoined(string outboxStore);
}
