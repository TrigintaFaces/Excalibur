// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;
using System.Globalization;

using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.Runtime;

using Excalibur.Dispatch;
using Excalibur.Inbox.Observability;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Excalibur.Inbox.DynamoDb;

/// <summary>
/// DynamoDB implementation of <see cref="IInboxStore"/>.
/// </summary>
/// <remarks>
/// <para>
/// This implementation provides message deduplication using DynamoDB's conditional writes.
/// Uses a composite key of (handler_type, message_id) for unique message identification.
/// </para>
/// <para>
/// The atomic first-writer-wins pattern is achieved using conditional PutItem with
/// attribute_not_exists condition.
/// </para>
/// </remarks>
[SuppressMessage("Maintainability", "CA1506:Avoid excessive class coupling",
	Justification = "Coordinator store that orchestrates inbox persistence, atomic claim, TTL, and table provisioning through the AWS SDK; high coupling is inherent and cannot be reduced without fragmenting cohesive behavior.")]
public sealed partial class DynamoDbInboxStore : IInboxStore, IProcessingTrackingInboxStore, IClaimableInboxStore, ILeasedInboxStore, IInboxStoreAdmin, IAsyncDisposable, IDisposable
{
	private readonly DynamoDbInboxOptions _options;
	private readonly ILogger<DynamoDbInboxStore> _logger;
	private readonly ITenantContext _tenantContext;
	private readonly SemaphoreSlim _initLock = new(1, 1);
	private IAmazonDynamoDB? _client;

	/// <summary>
	/// Whether this store CREATED the client and may therefore dispose it.
	/// </summary>
	/// <remarks>
	/// A consumer-supplied client is owned by the consumer. Disposing it here reaches outside this object
	/// and breaks every other holder: in a host that registers one IAmazonDynamoDB in DI, disposing this
	/// store would leave every other service with a dead client and no indication why. The rule is the
	/// ordinary one for injected dependencies -- dispose what you created, never what you were handed.
	/// </remarks>
	private readonly bool _ownsClient;

	private volatile bool _initialized;
	private volatile bool _disposed;

	/// <summary>
	/// Initializes a new instance of the <see cref="DynamoDbInboxStore"/> class.
	/// </summary>
	/// <param name="options">The configuration options.</param>
	/// <param name="logger">The logger instance.</param>
	/// <param name="tenantContext">
	/// The ambient tenant context. Required: this store partitions rows by tenant, and it resolves that
	/// partition from here, so there is no state in which the partition is undecided. A single-tenant host
	/// receives the framework default context and operates as the one canonical tenant.
	/// </param>
	public DynamoDbInboxStore(
		IOptions<DynamoDbInboxOptions> options,
		ILogger<DynamoDbInboxStore> logger,
		ITenantContext tenantContext)
	{
		ArgumentNullException.ThrowIfNull(options);
		ArgumentNullException.ThrowIfNull(logger);

		_options = options.Value;
		_options.Validate();
		_logger = logger;
		ArgumentNullException.ThrowIfNull(tenantContext);
		_tenantContext = tenantContext;

		// No client was supplied, so InitializeAsync will construct one (see the `_client ??= CreateClient()`
		// below). This store therefore OWNS it and must dispose it -- the symmetric half of not disposing a
		// consumer-supplied client: dispose exactly what you created.
		_ownsClient = true;
		LogDeduplicationWindow();
	}

	/// <summary>
	/// Initializes a new instance of the <see cref="DynamoDbInboxStore"/> class with an existing client.
	/// </summary>
	/// <param name="client">The DynamoDB client.</param>
	/// <param name="options">The configuration options.</param>
	/// <param name="logger">The logger instance.</param>
	/// <param name="tenantContext">
	/// The ambient tenant context. Required: this store partitions rows by tenant, and it resolves that
	/// partition from here, so there is no state in which the partition is undecided. A single-tenant host
	/// receives the framework default context and operates as the one canonical tenant.
	/// </param>
	public DynamoDbInboxStore(
		IAmazonDynamoDB client,
		IOptions<DynamoDbInboxOptions> options,
		ILogger<DynamoDbInboxStore> logger,
		ITenantContext tenantContext)
	{
		ArgumentNullException.ThrowIfNull(client);
		ArgumentNullException.ThrowIfNull(options);
		ArgumentNullException.ThrowIfNull(logger);

		_client = client;
		_ownsClient = false;
		_options = options.Value;
		_logger = logger;
		ArgumentNullException.ThrowIfNull(tenantContext);
		_tenantContext = tenantContext;

		// Do NOT mark initialized here: a consumer-supplied client still needs InitializeAsync to run the
		// table auto-create (CreateTableIfNotExists) + TTL enablement, otherwise the table is never created and
		// access surfaces as ResourceNotFoundException. InitializeAsync preserves this injected client.
		LogDeduplicationWindow();
	}

	/// <summary>
	/// States the deduplication window once, at construction.
	/// </summary>
	/// <remarks>
	/// The processed mark is what makes a redelivery a duplicate, so a mark that has EXPIRED cannot
	/// suppress anything: a redelivery arriving after this window is indistinguishable from a first
	/// delivery and the handler runs again, reporting success. Nothing reports the moment a mark expires,
	/// which is why the window is disclosed at start-up instead. The store is a singleton, so this runs
	/// once per process and costs nothing per message.
	/// </remarks>
	private void LogDeduplicationWindow()
	{
		if (_options.DefaultTtlSeconds <= 0)
		{
			_logger.LogInformation(
				"DynamoDB inbox deduplication marks never expire (DefaultTtlSeconds = {Ttl}), so the duplicate "
				+ "window is unbounded and marks accumulate until something removes them.",
				_options.DefaultTtlSeconds);
			return;
		}

		_logger.LogInformation(
			"DynamoDB inbox deduplication marks expire after {Window} (DefaultTtlSeconds = {Ttl}). A "
			+ "redelivery arriving later than this re-runs the handler and reports success. Raise it above "
			+ "the longest dead-letter replay, broker redrive or consumer-group offset reset you operate, or "
			+ "set 0 to disable expiry.",
			TimeSpan.FromSeconds(_options.DefaultTtlSeconds),
			_options.DefaultTtlSeconds);
	}

	/// <summary>
	/// Initializes the DynamoDB client.
	/// </summary>
	/// <param name="cancellationToken">Cancellation token.</param>
	public async ValueTask InitializeAsync(CancellationToken cancellationToken)
	{
		if (_initialized)
		{
			return;
		}

		await _initLock.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			if (_initialized)
			{
				return;
			}

			// Preserve a consumer-supplied client (injected via the client ctor); only create one when absent.
			_client ??= CreateClient();

			// Auto-create the table when missing (so a consumer-supplied client gets a usable table), else just
			// verify connectivity by describing it.
			if (_options.CreateTableIfNotExists)
			{
				await EnsureTableExistsAsync(cancellationToken).ConfigureAwait(false);
			}
			else
			{
				_ = await _client!.DescribeTableAsync(_options.TableName, cancellationToken).ConfigureAwait(false);
			}

			// Ensure DynamoDB TTL is enabled on the table so the per-item epoch ttl stamped on terminal
			// entries is actually honored — TTL is a no-op until enabled on the table.
			if (_options.DefaultTtlSeconds > 0)
			{
				var ttlDescription = await _client!.DescribeTimeToLiveAsync(
					new DescribeTimeToLiveRequest { TableName = _options.TableName },
					cancellationToken).ConfigureAwait(false);

				var ttlStatus = ttlDescription.TimeToLiveDescription?.TimeToLiveStatus;
				if (ttlStatus != TimeToLiveStatus.ENABLED && ttlStatus != TimeToLiveStatus.ENABLING)
				{
					_ = await _client!.UpdateTimeToLiveAsync(
						new UpdateTimeToLiveRequest
						{
							TableName = _options.TableName,
							TimeToLiveSpecification = new TimeToLiveSpecification
							{
								Enabled = true,
								AttributeName = _options.TtlAttributeName
							}
						},
						cancellationToken).ConfigureAwait(false);
				}
			}

			_initialized = true;
		}
		finally
		{
			_ = _initLock.Release();
		}
	}

	/// <summary>
	/// Ensures the inbox table exists, creating it (handler_type HASH + message_id RANGE, pay-per-request) when
	/// missing and waiting for it to become active. Mirrors the snapshot store's auto-create path.
	/// </summary>
	private async Task EnsureTableExistsAsync(CancellationToken cancellationToken)
	{
		try
		{
			_ = await _client!.DescribeTableAsync(_options.TableName, cancellationToken).ConfigureAwait(false);
		}
		catch (ResourceNotFoundException)
		{
			var createRequest = new CreateTableRequest
			{
				TableName = _options.TableName,
				KeySchema =
				[
					new KeySchemaElement { AttributeName = _options.PartitionKeyAttribute, KeyType = KeyType.HASH },
					new KeySchemaElement { AttributeName = _options.SortKeyAttribute, KeyType = KeyType.RANGE }
				],
				AttributeDefinitions =
				[
					new AttributeDefinition { AttributeName = _options.PartitionKeyAttribute, AttributeType = ScalarAttributeType.S },
					new AttributeDefinition { AttributeName = _options.SortKeyAttribute, AttributeType = ScalarAttributeType.S }
				],
				BillingMode = BillingMode.PAY_PER_REQUEST
			};

			try
			{
				_ = await _client!.CreateTableAsync(createRequest, cancellationToken).ConfigureAwait(false);
			}
			catch (ResourceInUseException)
			{
				// Multi-instance cold-start race: another instance created (or is creating) the table
				// between our DescribeTable and CreateTable. Benign — fall through to wait-for-active.
			}

			var describeRequest = new DescribeTableRequest { TableName = _options.TableName };
			TableStatus status;
			do
			{
				await Task.Delay(500, cancellationToken).ConfigureAwait(false);
				var describeResponse = await _client!.DescribeTableAsync(describeRequest, cancellationToken)
					.ConfigureAwait(false);
				status = describeResponse.Table.TableStatus;
			} while (status != TableStatus.ACTIVE);
		}
	}

	/// <inheritdoc/>
	public async ValueTask<InboxEntry> CreateEntryAsync(
		string messageId,
		string handlerType,
		string messageType,
		byte[] payload,
		IDictionary<string, object> metadata,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(handlerType);
		ArgumentException.ThrowIfNullOrWhiteSpace(messageType);
		ArgumentNullException.ThrowIfNull(payload);
		ArgumentNullException.ThrowIfNull(metadata);

		using var activity = InboxActivitySource.StartCreateEntryActivity(messageId, handlerType);

		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		var entry = new InboxEntry(messageId, handlerType, messageType, payload, metadata);

		var item = CreateItemFromEntry(entry);

		var request = new PutItemRequest
		{
			TableName = _options.TableName,
			Item = item,
			ConditionExpression = $"attribute_not_exists({_options.PartitionKeyAttribute})"
		};

		try
		{
			_ = await _client!.PutItemAsync(request, cancellationToken).ConfigureAwait(false);
			LogCreatedEntry(messageId, handlerType);
			return entry;
		}
		catch (ConditionalCheckFailedException)
		{
			throw new InvalidOperationException(
				$"Inbox entry already exists for message '{messageId}' and handler '{handlerType}'.");
		}
	}

	/// <inheritdoc/>
	public async ValueTask MarkProcessedAsync(string messageId, string handlerType, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(handlerType);

		using var activity = InboxActivitySource.StartMarkProcessedActivity(messageId, handlerType);

		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		var key = CreateKey(messageId, handlerType);
		var now = DateTimeOffset.UtcNow;

		// First check if entry exists and its current status
		var getRequest = new GetItemRequest { TableName = _options.TableName, Key = key, ConsistentRead = _options.UseConsistentReads };

		var getResponse = await _client!.GetItemAsync(getRequest, cancellationToken).ConfigureAwait(false);

		if (getResponse.Item == null || getResponse.Item.Count == 0)
		{
			throw new InvalidOperationException(
				$"Inbox entry not found for message '{messageId}' and handler '{handlerType}'.");
		}

		if (getResponse.Item.TryGetValue("status", out var statusAttr) &&
			int.Parse(statusAttr.N) == (int)InboxStatus.Processed)
		{
			throw new InvalidOperationException(
				$"Message '{messageId}' for handler '{handlerType}' is already marked as processed.");
		}

		var updateRequest = new UpdateItemRequest
		{
			TableName = _options.TableName,
			Key = key,
			UpdateExpression = "SET #status = :status, processed_at = :processed_at",
			ExpressionAttributeNames = new Dictionary<string, string> { ["#status"] = "status" },
			ExpressionAttributeValues = new Dictionary<string, AttributeValue>
			{
				[":status"] = new() { N = ((int)InboxStatus.Processed).ToString() },
				[":processed_at"] = new() { S = now.ToString("O") }
			}
		};

		// Stamp the per-item TTL (absolute epoch seconds) now that the entry is terminal so the dedup
		// record is reaped automatically once retention elapses.
		if (_options.DefaultTtlSeconds > 0)
		{
			updateRequest.UpdateExpression += ", #ttl = :ttl";
			updateRequest.ExpressionAttributeNames["#ttl"] = _options.TtlAttributeName;
			updateRequest.ExpressionAttributeValues[":ttl"] = new()
			{
				N = now.AddSeconds(_options.DefaultTtlSeconds).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)
			};
		}

		updateRequest.UpdateExpression += " REMOVE recovery_disposition, lease_expires_at, lease_token";
		_ = await _client!.UpdateItemAsync(updateRequest, cancellationToken).ConfigureAwait(false);
		LogMarkedProcessed(messageId, handlerType);
	}

	/// <inheritdoc/>
	public async ValueTask MarkProcessingAsync(string messageId, string handlerType, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(handlerType);

		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		var key = CreateKey(messageId, handlerType);
		var now = DateTimeOffset.UtcNow;

		var updateRequest = new UpdateItemRequest
		{
			TableName = _options.TableName,
			Key = key,
			UpdateExpression = "SET #status = :status, last_attempt_at = :attempt REMOVE recovery_disposition",
			// Processed is absorbing: the condition refuses rather than demoting a finalized entry back
			// to Processing, which would re-admit the message and run the handler again. A refusal and an
			// absent item raise the same exception, so the item that failed the condition is returned
			// with it — an item that came back exists and was refused by the status term, and no item
			// means there was nothing to mark.
			ConditionExpression = $"attribute_exists({_options.PartitionKeyAttribute}) AND #status <> :processed",
			ReturnValuesOnConditionCheckFailure = ReturnValuesOnConditionCheckFailure.ALL_OLD,
			ExpressionAttributeNames = new Dictionary<string, string> { ["#status"] = "status" },
			ExpressionAttributeValues = new Dictionary<string, AttributeValue>
			{
				[":status"] = new() { N = ((int)InboxStatus.Processing).ToString() },
				[":attempt"] = new() { S = now.ToString("O") },
				[":processed"] = new() { N = ((int)InboxStatus.Processed).ToString(System.Globalization.CultureInfo.InvariantCulture) }
			}
		};

		try
		{
			_ = await _client!.UpdateItemAsync(updateRequest, cancellationToken).ConfigureAwait(false);
			_logger.LogDebug("Marked inbox entry as processing for message {MessageId} and handler {HandlerType}", messageId, handlerType);
		}
		catch (ConditionalCheckFailedException ex) when (ex.Item is not { Count: > 0 })
		{
			throw new InvalidOperationException(
				$"Inbox entry not found for message '{messageId}' and handler '{handlerType}'.");
		}
		catch (ConditionalCheckFailedException)
		{
			_logger.LogDebug(
				"Skipped Processing transition for message {MessageId} and handler {HandlerType} (already finalized)",
				messageId, handlerType);
		}
	}

	/// <inheritdoc/>
	public async ValueTask<bool> TryMarkAsProcessedAsync(string messageId, string handlerType, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(handlerType);

		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		var now = DateTimeOffset.UtcNow;

		// Create a minimal item for atomic first-writer-wins using conditional PutItem
		var item = new Dictionary<string, AttributeValue>
		{
			[_options.PartitionKeyAttribute] = new() { S = handlerType },
			[_options.SortKeyAttribute] = new() { S = ComposeDedupTerm(messageId) },
			["message_id_raw"] = new() { S = messageId },
			["tenant_id"] = new() { S = TenantTerm },
			["message_type"] = new() { S = string.Empty },
			["payload"] = new() { B = new MemoryStream([]) },
			["status"] = new() { N = ((int)InboxStatus.Processed).ToString() },
			["received_at"] = new() { S = now.ToString("O") },
			["processed_at"] = new() { S = now.ToString("O") },
			["retry_count"] = new() { N = "0" }
		};

		// Terminal on creation (first-writer-wins) → stamp the per-item TTL epoch so the dedup
		// record is reaped automatically once retention elapses.
		if (_options.DefaultTtlSeconds > 0)
		{
			item[_options.TtlAttributeName] = new AttributeValue
			{
				N = now.AddSeconds(_options.DefaultTtlSeconds).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)
			};
		}

		var request = new PutItemRequest
		{
			TableName = _options.TableName,
			Item = item,
			ConditionExpression = $"attribute_not_exists({_options.PartitionKeyAttribute})"
		};

		try
		{
			_ = await _client!.PutItemAsync(request, cancellationToken).ConfigureAwait(false);
			LogFirstProcessor(messageId, handlerType);
			return true;
		}
		catch (ConditionalCheckFailedException)
		{
			// Item already exists - another processor got there first
			LogDuplicateDetected(messageId, handlerType);
			return false;
		}
	}

	/// <inheritdoc/>
	public async ValueTask<bool> TryClaimAsync(string messageId, string handlerType, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(handlerType);

		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		var now = DateTimeOffset.UtcNow;

		// Atomic first-writer-wins claim into the NON-TERMINAL Processing state via conditional PutItem. The
		// attribute_not_exists condition fails (ConditionalCheckFailedException) on conflict (already
		// claimed/processed) => not claimed. Finalized via MarkProcessedAsync, removed via ReleaseAsync. No TTL on
		// the non-terminal claim (a transient claim must not auto-reap; the terminal record gets the TTL).
		var item = new Dictionary<string, AttributeValue>
		{
			[_options.PartitionKeyAttribute] = new() { S = handlerType },
			[_options.SortKeyAttribute] = new() { S = ComposeDedupTerm(messageId) },
			["message_id_raw"] = new() { S = messageId },
			["tenant_id"] = new() { S = TenantTerm },
			["message_type"] = new() { S = string.Empty },
			["payload"] = new() { B = new MemoryStream([]) },
			["status"] = new() { N = ((int)InboxStatus.Processing).ToString() },
			["received_at"] = new() { S = now.ToString("O") },
			["retry_count"] = new() { N = "0" }
		};

		var request = new PutItemRequest
		{
			TableName = _options.TableName,
			Item = item,
			ConditionExpression = $"attribute_not_exists({_options.PartitionKeyAttribute})"
		};

		try
		{
			_ = await _client!.PutItemAsync(request, cancellationToken).ConfigureAwait(false);
			LogFirstProcessor(messageId, handlerType);
			return true;
		}
		catch (ConditionalCheckFailedException)
		{
			LogDuplicateDetected(messageId, handlerType);
			return false;
		}
	}

	/// <inheritdoc/>
	public async ValueTask ReleaseAsync(string messageId, string handlerType, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(handlerType);

		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		// Atomic conditional delete: remove the non-terminal claim only (status != Processed) so a
		// concurrently-finalized entry is never deleted. The condition also fails when the item is absent, which
		// we treat as a no-op (already removed or never claimed).
		var request = new DeleteItemRequest
		{
			TableName = _options.TableName,
			Key = CreateKey(messageId, handlerType),
			ConditionExpression = "#s <> :processed",
			ExpressionAttributeNames = new Dictionary<string, string> { ["#s"] = "status" },
			ExpressionAttributeValues = new Dictionary<string, AttributeValue>
			{
				[":processed"] = new() { N = ((int)InboxStatus.Processed).ToString() }
			}
		};

		try
		{
			_ = await _client!.DeleteItemAsync(request, cancellationToken).ConfigureAwait(false);
		}
		catch (ConditionalCheckFailedException)
		{
			// Item is finalized (Processed) or absent — never delete a finalized claim; no-op otherwise.
		}
	}

	/// <inheritdoc/>
	/// <remarks>
	/// <para>
	/// One conditional <c>UpdateItem</c>: it admits an absent, <see cref="InboxStatus.Received"/> or
	/// <see cref="InboxStatus.Failed"/> item, or a <see cref="InboxStatus.Processing"/> item whose recorded
	/// <c>lease_expires_at</c> is earlier than now. A Processing item with no recorded expiry (a claim taken
	/// through <see cref="TryClaimAsync(string, string, CancellationToken)"/>) is never admitted.
	/// </para>
	/// <para>
	/// <b>The expiry is compared on the caller's clock.</b> A DynamoDB condition expression has no server
	/// time function, so "now" and the written expiry are both supplied by the processor issuing the request.
	/// Two processors whose clocks differ by <c>d</c> can see a lease end up to <c>d</c> early, so keep host
	/// clock skew well below the processing timeout. Skew moves only the instant of takeover: the term is a
	/// random token compared for equality, so a holder whose lease was taken can never finalize the
	/// successor's entry, whatever the clocks say.
	/// </para>
	/// </remarks>
	public async ValueTask<LeaseToken?> TryAcquireLeaseAsync(
		string messageId,
		string handlerType,
		TimeSpan leaseDuration,
		CancellationToken cancellationToken) =>
		(await AcquireLeaseAsync(messageId, handlerType, leaseDuration, null, default, cancellationToken).ConfigureAwait(false))?.Token;

	/// <inheritdoc/>
	public ValueTask<InboxRetryLease?> TryAcquireRetryLeaseAsync(
		string messageId,
		string handlerType,
		TimeSpan leaseDuration,
		int maxAttempts,
		DateTimeOffset lastAttemptBefore,
		CancellationToken cancellationToken)
	{
		ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxAttempts);
		return AcquireLeaseAsync(messageId, handlerType, leaseDuration, maxAttempts, lastAttemptBefore, cancellationToken);
	}

	private async ValueTask<InboxRetryLease?> AcquireLeaseAsync(
		string messageId,
		string handlerType,
		TimeSpan leaseDuration,
		int? maxAttempts,
		DateTimeOffset lastAttemptBefore,
		CancellationToken cancellationToken,
		bool recoveryOnly = false)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(handlerType);

		ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(leaseDuration, TimeSpan.Zero);
		var tenant = TenantTerm;
		var key = CreateKey(tenant, messageId, handlerType);

		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		var now = DateTimeOffset.UtcNow;
		var token = Guid.NewGuid().ToString("N");

		var request = new UpdateItemRequest
		{
			TableName = _options.TableName,
			Key = key,
			UpdateExpression =
				"SET #status = :processing, lease_expires_at = :expires, lease_token = :token, "
				+ "message_id_raw = :raw, tenant_id = :tenant, "
				+ "message_type = if_not_exists(message_type, :empty), payload = if_not_exists(payload, :emptyPayload), "
				+ "received_at = if_not_exists(received_at, :now), retry_count = if_not_exists(retry_count, :zero), recovery_disposition = :zero",
			// THE FAILED DISJUNCT TESTS THE LEASE, AND THAT TERM IS LOAD-BEARING RATHER THAN DEFENSIVE.
			// Without it one write of status = Failed admits a second processor while a lease holder is
			// still inside its handler, whatever that write left behind -- so exactly-one-handler would
			// rest on having enumerated every writer of Failed and found each one clearing the term.
			// That is a claim over a population; this is a property of the admit step.
			//
			// The state is reachable on THIS store through its own public surface: both MarkFailedAsync
			// overloads write Failed with "REMOVE recovery_disposition" only, so they leave
			// lease_expires_at and lease_token standing -- unlike FailLeaseAsync below, which removes all
			// three. A caller holding a live lease that calls MarkFailedAsync therefore produced a Failed
			// item carrying a future term, and this condition used to admit it.
			//
			// attribute_not_exists is the IS NULL of this engine and must stay admissible: FailLeaseAsync
			// REMOVEs the attribute rather than nulling it, so dropping that half would strand every
			// entry failed through the lease-fenced path instead of only refusing the dangerous one.
			// Both halves are bound by InboxStoreConformanceTestKit
			// .FailedEntryHoldingALiveTerm_MustNotBeAdmittedByTheLeasePath.
			ConditionExpression =
				$"attribute_not_exists({_options.PartitionKeyAttribute}) OR #status = :received "
				+ "OR (#status = :failed AND (attribute_not_exists(lease_expires_at) OR lease_expires_at < :nowMs)) "
				+ "OR (#status = :processing AND lease_expires_at < :nowMs)",
			ExpressionAttributeNames = new Dictionary<string, string> { ["#status"] = "status" },
			ExpressionAttributeValues = new Dictionary<string, AttributeValue>
			{
				[":processing"] = new() { N = ((int)InboxStatus.Processing).ToString(CultureInfo.InvariantCulture) },
				[":received"] = new() { N = ((int)InboxStatus.Received).ToString(CultureInfo.InvariantCulture) },
				[":failed"] = new() { N = ((int)InboxStatus.Failed).ToString(CultureInfo.InvariantCulture) },
				[":expires"] = new() { N = (now + leaseDuration).ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture) },
				[":nowMs"] = new() { N = now.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture) },
				[":token"] = new() { S = token },
				[":raw"] = new() { S = messageId },
				[":tenant"] = new() { S = tenant },
				[":empty"] = new() { S = string.Empty },
				[":emptyPayload"] = new() { B = new MemoryStream([]) },
				[":now"] = new() { S = now.ToString("O") },
				[":zero"] = new() { N = "0" }
			}
		};

		if (maxAttempts.HasValue || recoveryOnly)
		{
			request.ConditionExpression = "attribute_exists(#status) AND (#status = :failed OR (#status = :processing AND lease_expires_at < :nowMs)) "
				+ "AND (attribute_not_exists(last_attempt_at) OR attribute_type(last_attempt_at, :nullType) OR last_attempt_at < :lastAttemptBefore)";
			request.ExpressionAttributeValues.Remove(":received");
			if (maxAttempts.HasValue)
			{
				request.ConditionExpression += " AND retry_count < :maxAttempts";
				request.ExpressionAttributeValues[":maxAttempts"] = new() { N = maxAttempts.Value.ToString(CultureInfo.InvariantCulture) };
			}

			if (recoveryOnly)
			{
				request.ConditionExpression += " AND (attribute_not_exists(recovery_disposition) OR recovery_disposition = :zero)";
			}
			request.ExpressionAttributeValues[":lastAttemptBefore"] = new() { S = lastAttemptBefore.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture) };
			request.ExpressionAttributeValues[":nullType"] = new() { S = "NULL" };
			request.ReturnValues = ReturnValue.ALL_NEW;
		}

		try
		{
			var response = await _client!.UpdateItemAsync(request, cancellationToken).ConfigureAwait(false);
			LogFirstProcessor(messageId, handlerType);
			var retryCount = maxAttempts.HasValue || recoveryOnly
				? int.Parse(response.Attributes["retry_count"].N, CultureInfo.InvariantCulture)
				: 0;
			return new InboxRetryLease(new LeaseToken(token), retryCount);
		}
		catch (ConditionalCheckFailedException)
		{
			LogDuplicateDetected(messageId, handlerType);
			return null;
		}
	}

	/// <inheritdoc/>
	public async ValueTask<bool> CompleteAsync(
		string messageId,
		string handlerType,
		LeaseToken lease,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(handlerType);

		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		var now = DateTimeOffset.UtcNow;
		var setClause = "SET #status = :processed, processed_at = :processedAt";
		var request = new UpdateItemRequest
		{
			TableName = _options.TableName,
			Key = CreateKey(messageId, handlerType),
			// Not fenced by the term: the handler's effects happened whoever holds the lease now, so the
			// processed mark is recorded by whoever finishes and never undone. Removing the lease token leaves a
			// successor no term its own failure could match.
			ConditionExpression = "attribute_exists(#status) AND #status <> :processed",
			ExpressionAttributeNames = new Dictionary<string, string> { ["#status"] = "status" },
			ExpressionAttributeValues = new Dictionary<string, AttributeValue>
			{
				[":processed"] = new() { N = ((int)InboxStatus.Processed).ToString(CultureInfo.InvariantCulture) },
				[":processedAt"] = new() { S = now.ToString("O") }
			}
		};

		// Terminal now: stamp the per-item TTL so the dedup record is reaped once retention elapses.
		if (_options.DefaultTtlSeconds > 0)
		{
			setClause += ", #ttl = :ttl";
			request.ExpressionAttributeNames["#ttl"] = _options.TtlAttributeName;
			request.ExpressionAttributeValues[":ttl"] = new()
			{
				N = now.AddSeconds(_options.DefaultTtlSeconds).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)
			};
		}

		request.UpdateExpression = setClause + " REMOVE lease_expires_at, lease_token, recovery_disposition";

		try
		{
			_ = await _client!.UpdateItemAsync(request, cancellationToken).ConfigureAwait(false);
			LogMarkedProcessed(messageId, handlerType);
			return true;
		}
		catch (ConditionalCheckFailedException)
		{
			// Already processed by another delivery, or no entry: report whether the mark now stands.
			return await IsProcessedAsync(messageId, handlerType, cancellationToken).ConfigureAwait(false);
		}
	}

	/// <inheritdoc/>
	public ValueTask<bool> FailAsync(
		string messageId,
		string handlerType,
		LeaseToken lease,
		string errorMessage,
		CancellationToken cancellationToken) =>
		FailLeaseAsync(messageId, handlerType, lease, errorMessage, null, cancellationToken);

	/// <inheritdoc/>
	public ValueTask<bool> FailRetryAsync(
		string messageId,
		string handlerType,
		InboxRetryLease lease,
		string errorMessage,
		DateTimeOffset? nextAttemptAt,
		CancellationToken cancellationToken)
	{
		if (nextAttemptAt.HasValue)
		{
			throw new NotSupportedException("This inbox store does not persist per-entry retry schedules.");
		}

		return FailLeaseAsync(messageId, handlerType, lease.Token, errorMessage, lease.RetryCount, cancellationToken);
	}

	private async ValueTask<bool> FailLeaseAsync(
		string messageId,
		string handlerType,
		LeaseToken lease,
		string errorMessage,
		int? expectedRetryCount,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(handlerType);
		ArgumentNullException.ThrowIfNull(errorMessage);
		if (string.IsNullOrEmpty(lease.Value))
		{
			return false;
		}


		var key = CreateKey(messageId, handlerType);
		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		var request = new UpdateItemRequest
		{
			TableName = _options.TableName,
			Key = key,
			UpdateExpression =
				"SET #status = :failed, last_error = :error, last_attempt_at = :attempt, retry_count = retry_count + :inc "
				+ "REMOVE lease_expires_at, lease_token, recovery_disposition",
			ConditionExpression = "lease_token = :token AND #status = :processing",
			ExpressionAttributeNames = new Dictionary<string, string> { ["#status"] = "status" },
			ExpressionAttributeValues = new Dictionary<string, AttributeValue>
			{
				[":failed"] = new() { N = ((int)InboxStatus.Failed).ToString(CultureInfo.InvariantCulture) },
				[":processing"] = new() { N = ((int)InboxStatus.Processing).ToString(CultureInfo.InvariantCulture) },
				[":error"] = new() { S = errorMessage },
				[":attempt"] = new() { S = DateTimeOffset.UtcNow.ToString("O") },
				[":inc"] = new() { N = "1" },
				[":token"] = new() { S = lease.Value }
			}
		};

		if (expectedRetryCount.HasValue)
		{
			request.ConditionExpression += " AND retry_count = :expectedRetryCount";
			request.ExpressionAttributeValues[":expectedRetryCount"] = new() { N = expectedRetryCount.Value.ToString(CultureInfo.InvariantCulture) };
		}

		try
		{
			_ = await _client!.UpdateItemAsync(request, cancellationToken).ConfigureAwait(false);
			LogMarkedFailed(messageId, handlerType, errorMessage);
			return true;
		}
		catch (ConditionalCheckFailedException)
		{
			return false;
		}
	}

	/// <inheritdoc/>
	public async ValueTask<bool> IsProcessedAsync(string messageId, string handlerType, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(handlerType);

		using var activity = InboxActivitySource.StartExistsActivity(messageId, handlerType);

		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		var key = CreateKey(messageId, handlerType);

		var request = new GetItemRequest
		{
			TableName = _options.TableName,
			Key = key,
			ConsistentRead = _options.UseConsistentReads,
			ProjectionExpression = "#status",
			ExpressionAttributeNames = new Dictionary<string, string> { ["#status"] = "status" }
		};

		var response = await _client!.GetItemAsync(request, cancellationToken).ConfigureAwait(false);

		if (response.Item == null || response.Item.Count == 0)
		{
			return false;
		}

		return response.Item.TryGetValue("status", out var statusAttr) &&
			   int.Parse(statusAttr.N) == (int)InboxStatus.Processed;
	}

	/// <inheritdoc/>
	public async ValueTask<InboxEntry?> GetEntryAsync(string messageId, string handlerType, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(handlerType);

		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		var key = CreateKey(messageId, handlerType);

		var request = new GetItemRequest { TableName = _options.TableName, Key = key, ConsistentRead = _options.UseConsistentReads };

		var response = await _client!.GetItemAsync(request, cancellationToken).ConfigureAwait(false);

		if (response.Item == null || response.Item.Count == 0)
		{
			return null;
		}

		return ItemToEntry(response.Item);
	}

	/// <inheritdoc/>
	public async ValueTask<InboxMarkFailedOutcome> MarkFailedAsync(string messageId, string handlerType, string errorMessage, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(handlerType);
		ArgumentNullException.ThrowIfNull(errorMessage);

		using var activity = InboxActivitySource.StartMarkFailedActivity(messageId, handlerType);

		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		var key = CreateKey(messageId, handlerType);
		var now = DateTimeOffset.UtcNow;

		var updateRequest = new UpdateItemRequest
		{
			TableName = _options.TableName,
			Key = key,
			UpdateExpression =
				"SET #status = :status, last_error = :error, last_attempt_at = :attempt, retry_count = retry_count + :inc REMOVE recovery_disposition",
			// Processed is absorbing: the condition refuses rather than demoting a finalized entry to
			// Failed, which would make it re-admittable and run the handler again.
			ConditionExpression = $"attribute_exists({_options.PartitionKeyAttribute}) AND #status <> :processed",
			// THE CONDITION'S OWN EVALUATION REPORTS WHICH CLAUSE REFUSED. Both clauses raise the same
			// ConditionalCheckFailedException, so without this the two refusals are indistinguishable and the
			// catch below reported both as "entry doesn't exist". DynamoDB has no conditional update expression
			// to push the guard into, so this is what replaces one: the refused item is returned BY the failed
			// conditional check itself, from the same atomic evaluation, never by a read issued afterwards.
			// No item in the failure means nothing was there to check; an item means it was terminal.
			ReturnValuesOnConditionCheckFailure = ReturnValuesOnConditionCheckFailure.ALL_OLD,
			ExpressionAttributeNames = new Dictionary<string, string> { ["#status"] = "status" },
			ExpressionAttributeValues = new Dictionary<string, AttributeValue>
			{
				[":status"] = new() { N = ((int)InboxStatus.Failed).ToString() },
				[":error"] = new() { S = errorMessage },
				[":attempt"] = new() { S = now.ToString("O") },
				[":inc"] = new() { N = "1" },
				[":processed"] = new() { N = ((int)InboxStatus.Processed).ToString(System.Globalization.CultureInfo.InvariantCulture) }
			}
		};

		try
		{
			_ = await _client!.UpdateItemAsync(updateRequest, cancellationToken).ConfigureAwait(false);
		}
		catch (ConditionalCheckFailedException ex)
		{
			return ex.Item is { Count: > 0 }
				? InboxMarkFailedOutcome.AlreadyProcessed
				: InboxMarkFailedOutcome.EntryNotFound;
		}

		LogMarkedFailed(messageId, handlerType, errorMessage);

		return InboxMarkFailedOutcome.Applied;
	}

	/// <inheritdoc/>
	public async ValueTask<InboxMarkFailedOutcome> MarkFailedAsync(
		KeyedTenantPartition tenant,
		string messageId,
		string handlerType,
		string errorMessage,
		int retryCount,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(tenant);
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(handlerType);
		ArgumentNullException.ThrowIfNull(errorMessage);

		using var activity = InboxActivitySource.StartMarkFailedActivity(messageId, handlerType);

		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		// THE TENANT IS THE CALLER'S, NOT THE AMBIENT ONE. A caller reading the estate-wide drain sees items
		// from every partition, so a sort key composed from ambient context would address a different
		// partition than the read that produced the entry, with nothing in either signature to say so.
		var key = CreateKey(tenant.TenantId, messageId, handlerType);
		var now = DateTimeOffset.UtcNow;

		// Set retry_count EXACTLY (no increment) so a transient short-circuit leaves the entry
		// re-admittable without consuming a delivery attempt.
		var updateRequest = new UpdateItemRequest
		{
			TableName = _options.TableName,
			Key = key,
			UpdateExpression =
				"SET #status = :status, last_error = :error, last_attempt_at = :attempt, retry_count = :retryCount REMOVE recovery_disposition",
			// Processed is absorbing: the condition refuses rather than demoting a finalized entry to
			// Failed, which would make it re-admittable and run the handler again.
			ConditionExpression = $"attribute_exists({_options.PartitionKeyAttribute}) AND #status <> :processed",
			// THE CONDITION'S OWN EVALUATION REPORTS WHICH CLAUSE REFUSED. Both clauses raise the same
			// ConditionalCheckFailedException, and the comment here used to read "entry doesn't exist" for
			// both -- so a caller marking an already-processed entry was told the same thing as one
			// addressing a tenant it had no entry in. DynamoDB has no conditional update expression to push
			// the guard into, so this is what replaces one: the refused item is returned BY the failed
			// conditional check itself, from the same atomic evaluation, never by a read issued afterwards.
			// No item in the failure means nothing was there to check; an item means it was terminal.
			ReturnValuesOnConditionCheckFailure = ReturnValuesOnConditionCheckFailure.ALL_OLD,
			ExpressionAttributeNames = new Dictionary<string, string> { ["#status"] = "status" },
			ExpressionAttributeValues = new Dictionary<string, AttributeValue>
			{
				[":status"] = new() { N = ((int)InboxStatus.Failed).ToString(System.Globalization.CultureInfo.InvariantCulture) },
				[":error"] = new() { S = errorMessage },
				[":attempt"] = new() { S = now.ToString("O") },
				[":retryCount"] = new() { N = retryCount.ToString(System.Globalization.CultureInfo.InvariantCulture) },
				[":processed"] = new() { N = ((int)InboxStatus.Processed).ToString(System.Globalization.CultureInfo.InvariantCulture) }
			}
		};

		try
		{
			_ = await _client!.UpdateItemAsync(updateRequest, cancellationToken).ConfigureAwait(false);
		}
		catch (ConditionalCheckFailedException ex)
		{
			return ex.Item is { Count: > 0 }
				? InboxMarkFailedOutcome.AlreadyProcessed
				: InboxMarkFailedOutcome.EntryNotFound;
		}

		LogMarkedFailed(messageId, handlerType, errorMessage);

		return InboxMarkFailedOutcome.Applied;
	}

	/// <inheritdoc/>
	public async ValueTask<IEnumerable<InboxEntry>> GetAllTenantsFailedEntriesAsync(
		int maxRetries,
		DateTimeOffset? olderThan,
		int batchSize,
		CancellationToken cancellationToken)
	{
		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		// DynamoDB requires a Scan for this query pattern (filtering by status across all partitions).
		// A Processing item whose lease has run out belongs to a processor that died holding it, and this read
		// is the only one that ever offers it again. A Processing item with no recorded expiry is a live
		// caller-governed claim and is not selected. The lease acquisition the drain issues next decides the
		// takeover atomically, so this read only nominates candidates.
		// The age cut-off applies to the Failed arm only: an expired lease is already its own age criterion.
		var failedClause = "#status = :failed";
		var expressionValues = new Dictionary<string, AttributeValue>
		{
			[":failed"] = new() { N = ((int)InboxStatus.Failed).ToString() },
			[":processing"] = new() { N = ((int)InboxStatus.Processing).ToString(CultureInfo.InvariantCulture) },
			[":nowMs"] = new() { N = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture) }
		};

		if (olderThan.HasValue)
		{
			failedClause += " AND last_attempt_at < :olderThan";
			expressionValues[":olderThan"] = new() { S = olderThan.Value.ToString("O") };
		}

		var filterExpressions = new List<string> { $"(({failedClause}) OR (#status = :processing AND lease_expires_at < :nowMs))" };

		if (maxRetries > 0)
		{
			filterExpressions.Add("retry_count < :maxRetries");
			expressionValues[":maxRetries"] = new() { N = maxRetries.ToString() };
		}

		var request = new ScanRequest
		{
			TableName = _options.TableName,
			FilterExpression = string.Join(" AND ", filterExpressions),
			ExpressionAttributeNames = new Dictionary<string, string> { ["#status"] = "status" },
			ExpressionAttributeValues = expressionValues,
			Limit = batchSize
		};

		var results = new List<InboxEntry>();
		ScanResponse? response = null;

		do
		{
			if (response?.LastEvaluatedKey?.Count > 0)
			{
				request.ExclusiveStartKey = response.LastEvaluatedKey;
			}

			response = await _client!.ScanAsync(request, cancellationToken).ConfigureAwait(false);

			foreach (var item in response.Items)
			{
				if (results.Count >= batchSize)
				{
					break;
				}

				results.Add(ItemToEntry(item));
			}
		} while (results.Count < batchSize && response.LastEvaluatedKey?.Count > 0);

		return results.OrderBy(e => e.RetryCount).ThenBy(e => e.LastAttemptAt);
	}

	/// <inheritdoc/>
	public async ValueTask<IEnumerable<InboxEntry>> GetAllTenantsEntriesAsync(CancellationToken cancellationToken)
	{
		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		var request = new ScanRequest { TableName = _options.TableName };
		var results = new List<InboxEntry>();
		ScanResponse? response = null;

		do
		{
			if (response?.LastEvaluatedKey?.Count > 0)
			{
				request.ExclusiveStartKey = response.LastEvaluatedKey;
			}

			response = await _client!.ScanAsync(request, cancellationToken).ConfigureAwait(false);
			results.AddRange(response.Items.Select(ItemToEntry));
		} while (response.LastEvaluatedKey?.Count > 0);

		return results;
	}

	/// <inheritdoc/>
	public async ValueTask<InboxStatistics> GetAllTenantsStatisticsAsync(CancellationToken cancellationToken)
	{
		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		// DynamoDB doesn't support aggregations natively, so we need to scan
		var request = new ScanRequest
		{
			TableName = _options.TableName,
			ProjectionExpression = "#status",
			ExpressionAttributeNames = new Dictionary<string, string> { ["#status"] = "status" }
		};

		var total = 0;
		var processed = 0;
		var failed = 0;
		var pending = 0;
		ScanResponse? response = null;

		do
		{
			if (response?.LastEvaluatedKey?.Count > 0)
			{
				request.ExclusiveStartKey = response.LastEvaluatedKey;
			}

			response = await _client!.ScanAsync(request, cancellationToken).ConfigureAwait(false);

			foreach (var item in response.Items)
			{
				total++;

				if (item.TryGetValue("status", out var statusAttr))
				{
					var status = (InboxStatus)int.Parse(statusAttr.N);
					switch (status)
					{
						case InboxStatus.Processed:
							processed++;
							break;

						case InboxStatus.Failed:
							failed++;
							break;

						case InboxStatus.Received:
						case InboxStatus.Processing:
							pending++;
							break;

						default:
							break;
					}
				}
			}
		} while (response.LastEvaluatedKey?.Count > 0);

		return new InboxStatistics { TotalEntries = total, ProcessedEntries = processed, FailedEntries = failed, PendingEntries = pending };
	}

	/// <inheritdoc/>
	public async ValueTask<int> CleanupAllTenantsProcessedEntriesAsync(DateTimeOffset olderThan, CancellationToken cancellationToken)
	{
		using var activity = InboxActivitySource.StartCleanupActivity();

		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		// First, find all processed entries older than cutoff
		var scanRequest = new ScanRequest
		{
			TableName = _options.TableName,
			FilterExpression = "#status = :processed AND processed_at < :cutoff",
			ProjectionExpression = $"{_options.PartitionKeyAttribute}, {_options.SortKeyAttribute}",
			ExpressionAttributeNames = new Dictionary<string, string> { ["#status"] = "status" },
			ExpressionAttributeValues = new Dictionary<string, AttributeValue>
			{
				[":processed"] = new() { N = ((int)InboxStatus.Processed).ToString() },
				[":cutoff"] = new() { S = olderThan.ToString("O") }
			}
		};

		var itemsToDelete = new List<Dictionary<string, AttributeValue>>();
		ScanResponse? scanResponse = null;

		do
		{
			if (scanResponse?.LastEvaluatedKey?.Count > 0)
			{
				scanRequest.ExclusiveStartKey = scanResponse.LastEvaluatedKey;
			}

			scanResponse = await _client!.ScanAsync(scanRequest, cancellationToken).ConfigureAwait(false);
			itemsToDelete.AddRange(scanResponse.Items);
		} while (scanResponse.LastEvaluatedKey?.Count > 0);

		// Delete in batches of 25 (DynamoDB limit)
		var deletedCount = 0;
		const int batchSize = 25;

		for (var i = 0; i < itemsToDelete.Count; i += batchSize)
		{
			var batch = itemsToDelete.Skip(i).Take(batchSize).ToList();
			var writeRequests = batch.Select(item => new WriteRequest
			{
				DeleteRequest = new DeleteRequest
				{
					Key = new Dictionary<string, AttributeValue>
					{
						[_options.PartitionKeyAttribute] = item[_options.PartitionKeyAttribute],
						[_options.SortKeyAttribute] = item[_options.SortKeyAttribute]
					}
				}
			}).ToList();

			var batchRequest = new BatchWriteItemRequest
			{
				RequestItems = new Dictionary<string, List<WriteRequest>> { [_options.TableName] = writeRequests }
			};

			var batchResponse = await _client!.BatchWriteItemAsync(batchRequest, cancellationToken)
				.ConfigureAwait(false);

			deletedCount += writeRequests.Count - (batchResponse.UnprocessedItems.TryGetValue(_options.TableName, out var unprocessed)
				? unprocessed.Count
				: 0);
		}

		LogCleanedUp(deletedCount, olderThan);
		return deletedCount;
	}

	/// <inheritdoc/>
	public void Dispose()
	{
		if (_disposed)
		{
			return;
		}

		_disposed = true;

		if (_ownsClient)
		{
			_client?.Dispose();
		}

		_initLock?.Dispose();
	}

	/// <inheritdoc/>
	public async ValueTask DisposeAsync()
	{
		if (_disposed)
		{
			return;
		}

		_disposed = true;

		if (_ownsClient)
		{
			_client?.Dispose();
		}

		_initLock?.Dispose();

		await ValueTask.CompletedTask.ConfigureAwait(false);
	}

	/// <summary>
	/// Gets the ambient tenant term used to discriminate the dedup key.
	/// </summary>
	/// <remarks>
	/// Always a concrete, non-empty term: an unscoped host resolves to the reserved untenanted sentinel
	/// rather than to <see langword="null"/>, so the key shape never varies by tenancy mode.
	/// </remarks>
	private string TenantTerm =>
		KeyedTenantPartition.FromContext(_tenantContext).TenantId;

	/// <summary>
	/// Composes the sort-key term that identifies an inbox entry within its handler partition.
	/// </summary>
	/// <remarks>
	/// The tenant term is part of the DEDUP KEY, not merely a carried attribute. Without it the key is
	/// (handler_type, message_id), so two tenants processing messages that share a message id collide:
	/// the second write fails the conditional put, the caller reads that as a duplicate, and the message
	/// is dropped. That is a cross-tenant isolation breach and a silent message-loss bug at once, and it
	/// fails on the SUCCESS path — a suppressed message is indistinguishable from a genuine duplicate.
	/// <para>
	/// Every read and every write goes through this one method, so the write key and the lookup key
	/// cannot drift apart: composing on one side only would make each tenant unable to find its own
	/// entries, which is the failure this shape is built to make inexpressible.
	/// </para>
	/// </remarks>
	private string ComposeDedupTerm(string messageId) =>
		ComposeDedupTerm(TenantTerm, messageId);

	// The tenant-EXPLICIT composition. Required wherever a key is built for an item that may belong to a
	// tenant other than the caller's -- the administrative mark-failed is handed the partition rather than
	// resolving one, because the entry it addresses came off an estate-wide read.
	private static string ComposeDedupTerm(string tenantTerm, string messageId) =>
		$"{EscapeSegment(tenantTerm)}:{EscapeSegment(messageId)}";

	// The ':' joining the two terms is not injective on its own. Neither the tenant term nor the message id
	// is validated against any charset -- both are caller data -- so tenant "a:b" with message "c" and
	// tenant "a" with message "b:c" both composed the sort key "a:b:c" and shared one item. This is the
	// dedup key, so the collision does not surface as an error: the second message fails the conditional
	// put, the caller reads that as a duplicate, and the message is dropped -- silently, across a tenant
	// boundary.
	//
	// '%' is escaped FIRST and is what makes the encoding reversible. Escaping only ':' would map the
	// distinct terms "a:b" and "a%3Ab" onto one sort key -- a collision introduced by the escaping itself.
	//
	// This is deliberately a no-op for any term containing neither '%' nor ':'. The sort key is PERSISTED,
	// so an encoding that moved every existing item would orphan every in-flight dedup record on upgrade
	// and re-deliver already-processed messages. Only the previously-ambiguous keys change.
	private static string EscapeSegment(string value) =>
		SegmentedKey.Escape(value);

	private Dictionary<string, AttributeValue> CreateKey(string messageId, string handlerType) =>
		CreateKey(TenantTerm, messageId, handlerType);

	// The tenant-EXPLICIT key. See ComposeDedupTerm(string, string).
	private Dictionary<string, AttributeValue> CreateKey(string tenantTerm, string messageId, string handlerType) =>
		new()
		{
			[_options.PartitionKeyAttribute] = new AttributeValue { S = handlerType },
			[_options.SortKeyAttribute] = new AttributeValue { S = ComposeDedupTerm(tenantTerm, messageId) }
		};

	private Dictionary<string, AttributeValue> CreateItemFromEntry(InboxEntry entry)
	{
		var item = new Dictionary<string, AttributeValue>
		{
			[_options.PartitionKeyAttribute] = new() { S = entry.HandlerType },
			// Composed, never the bare MessageId: this must match CreateKey or a tenant cannot read back
			// the entry it just wrote.
			[_options.SortKeyAttribute] = new() { S = ComposeDedupTerm(entry.MessageId) },
			// Carried as its own attribute too, so the un-composed id survives for projection and
			// diagnostics without anyone having to parse it back out of the sort key.
			["message_id_raw"] = new() { S = entry.MessageId },
			["tenant_id"] = new() { S = TenantTerm },
			["message_type"] = new() { S = entry.MessageType },
			["payload"] = new() { B = new MemoryStream(entry.Payload) },
			["status"] = new() { N = ((int)entry.Status).ToString() },
			["received_at"] = new() { S = entry.ReceivedAt.ToString("O") },
			["retry_count"] = new() { N = entry.RetryCount.ToString() },
			["recovery_disposition"] = new() { N = ((int)entry.RecoveryDisposition).ToString(CultureInfo.InvariantCulture) }
		};

		// Add metadata as a map
		if (entry.Metadata.Count > 0)
		{
			item["metadata"] = new AttributeValue
			{
				M = entry.Metadata.ToDictionary(
					kvp => kvp.Key,
					kvp => new AttributeValue { S = kvp.Value?.ToString() ?? string.Empty })
			};
		}

		return item;
	}

	private InboxEntry ItemToEntry(Dictionary<string, AttributeValue> item)
	{
		// Extract metadata first for the object initializer
		IDictionary<string, object> metadata = new Dictionary<string, object>(StringComparer.Ordinal);
		if (item.TryGetValue("metadata", out var m) && m.M != null)
		{
			metadata = m.M.ToDictionary(
				kvp => kvp.Key,
				kvp => (object)kvp.Value.S);
		}

		var entry = new InboxEntry
		{
			// The sort key is the tenant-composed dedup term, so the caller-facing MessageId comes from
			// the raw attribute. Falling back to the sort key would hand the caller "{tenant}:{id}" as
			// though it were their message id.
			MessageId = item.TryGetValue("message_id_raw", out var rawId) ? rawId.S : item[_options.SortKeyAttribute].S,
			HandlerType = item[_options.PartitionKeyAttribute].S,
			MessageType = item.TryGetValue("message_type", out var mt) ? mt.S : string.Empty,
			Payload = item.TryGetValue("payload", out var p) ? p.B.ToArray() : [],
			Status = item.TryGetValue("status", out var s) ? (InboxStatus)int.Parse(s.N) : InboxStatus.Received,
			ReceivedAt = item.TryGetValue("received_at", out var ra) ? DateTimeOffset.Parse(ra.S, CultureInfo.InvariantCulture) : DateTimeOffset.UtcNow,
			RetryCount = item.TryGetValue("retry_count", out var rc) ? int.Parse(rc.N) : 0,
			RecoveryDisposition = item.TryGetValue("recovery_disposition", out var disposition)
				? (InboxRecoveryDisposition)int.Parse(disposition.N, CultureInfo.InvariantCulture)
				: InboxRecoveryDisposition.None,
			ProcessedAt = item.TryGetValue("processed_at", out var pa) && !string.IsNullOrEmpty(pa.S)
				? DateTimeOffset.Parse(pa.S, CultureInfo.InvariantCulture)
				: null,
			LastAttemptAt = item.TryGetValue("last_attempt_at", out var la) && !string.IsNullOrEmpty(la.S)
				? DateTimeOffset.Parse(la.S, CultureInfo.InvariantCulture)
				: null,
			LastError = item.TryGetValue("last_error", out var le) && !string.IsNullOrEmpty(le.S)
				? le.S
				: null,

			// The tenant is WRITTEN on every path (:404, :463, :1029) and was never read back, so every
			// entry this mapper produced was unattributable. This mapper serves BOTH the scoped read
			// (:575) and the cross-tenant sweep (:758, :782), which is why no differential check between
			// those two paths could ever have detected it -- they were equally wrong. Absent maps to null,
			// matching what the SQL providers answer on a schema without the column; the writer composes a
			// real tenant or the reserved untenanted sentinel and never an empty string.
			TenantId = item.TryGetValue("tenant_id", out var tid) && !string.IsNullOrEmpty(tid.S)
				? tid.S
				: null,
			Metadata = metadata
		};

		return entry;
	}

	private IAmazonDynamoDB CreateClient()
	{
		var config = new AmazonDynamoDBConfig
		{
			Timeout = TimeSpan.FromSeconds(_options.Connection.TimeoutInSeconds),
			MaxErrorRetry = _options.Connection.MaxRetryAttempts
		};

		if (!string.IsNullOrWhiteSpace(_options.Connection.ServiceUrl))
		{
			config.ServiceURL = _options.Connection.ServiceUrl;
		}
		else if (_options.GetRegionEndpoint() is { } region)
		{
			config.RegionEndpoint = region;
		}

		if (!string.IsNullOrWhiteSpace(_options.Connection.AccessKey) && !string.IsNullOrWhiteSpace(_options.Connection.SecretKey))
		{
			var credentials = new BasicAWSCredentials(_options.Connection.AccessKey, _options.Connection.SecretKey);
			return new AmazonDynamoDBClient(credentials, config);
		}

		return new AmazonDynamoDBClient(config);
	}

	private async Task EnsureInitializedAsync(CancellationToken cancellationToken)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);

		if (!_initialized)
		{
			await InitializeAsync(cancellationToken).ConfigureAwait(false);
		}
	}
}
