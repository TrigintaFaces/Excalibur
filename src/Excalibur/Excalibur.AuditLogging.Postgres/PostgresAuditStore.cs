// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.Json;
using System.Text.RegularExpressions;

using Dapper;

using Excalibur.Compliance;
using Excalibur.Dispatch;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using Npgsql;

namespace Excalibur.AuditLogging.Postgres;

/// <summary>
/// Postgres implementation of <see cref="IAuditStore"/> using Dapper and Npgsql.
/// </summary>
/// <remarks>
/// <para>
/// This implementation provides:
/// - Hash-chain integrity for tamper detection
/// - Tenant-scoped reads, resolved from the ambient tenant context rather than from the caller's query
/// - Indexes for the compliance query patterns this store issues, in the provisioning script shipped
///   under <c>scripts/</c> in this package
/// </para>
/// <para>
/// Retention is offered as a capability, not a member of <see cref="IAuditStore"/>: this store implements
/// <see cref="IAuditPurgeCapability"/>, discoverable via <see cref="IServiceProvider.GetService(Type)"/>,
/// which permanently removes events older than a caller-supplied cutoff, either estate-wide or confined to
/// one tenant partition.
/// </para>
/// <para>
/// Not provided by this type, so that the absence is explicit rather than inferred: it offers no batch or
/// bulk insert; <c>StoreAsync</c> writes one event per call, which the hash chain requires in order to link
/// each event to the tag preceding it.
/// </para>
/// </remarks>
public sealed partial class PostgresAuditStore : IAuditStore, IDurableAuditStore, IAuditPurgeCapability, IAuditActorIndexedStore, IAuditActorIndexMaintenance, IDisposable
{
	private readonly PostgresAuditOptions _options;
	private readonly IAuditIntegrityStrategy _integrity;
	private readonly AuditActorIndex _actorIndex;
	private readonly ITenantContext _tenantContext;
	/// <summary>
	/// Gets the tenant term this store runs under, resolved in one place so every statement it builds binds
	/// the same value. The context is a required dependency, so the term is decided identically on every
	/// path: the store cannot resolve one partition on write and a different one on read.
	/// </summary>
	private TenantScope CurrentTenantScope =>
		TenantScope.FromContext(_tenantContext);

	private readonly ILogger<PostgresAuditStore> _logger;

	// Present only when durable export is registered. The intents it writes commit or roll back with the row.
	private readonly PostgresAuditExportOutbox? _exportOutbox;
	private readonly SemaphoreSlim _hashChainLock = new(1, 1);
	private volatile bool _disposed;

	/// <summary>
	/// Initializes a new instance of the <see cref="PostgresAuditStore"/> class.
	/// </summary>
	/// <param name="options">The store options.</param>
	/// <param name="integrity">The keyed integrity strategy that tags every record.</param>
	/// <param name="signingKeys">
	/// The audit signing key provider. The actor index key is derived from it, per tenant, so a record's actor can be
	/// looked up although the actor id is stored encrypted.
	/// </param>
	/// <param name="tenantContext">The ambient tenant every read and write is scoped to.</param>
	/// <param name="logger">The logger.</param>
	public PostgresAuditStore(
		IOptions<PostgresAuditOptions> options,
		IAuditIntegrityStrategy integrity,
		IAuditSigningKeyProvider signingKeys,
		ITenantContext tenantContext,
		ILogger<PostgresAuditStore> logger)
		: this(options, integrity, signingKeys, tenantContext, logger, exportOutbox: null)
	{
	}

	/// <summary>
	/// Initializes a new instance of the <see cref="PostgresAuditStore"/> class that also writes an export
	/// intent per registered exporter in each audit row's transaction.
	/// </summary>
	internal PostgresAuditStore(
		IOptions<PostgresAuditOptions> options,
		IAuditIntegrityStrategy integrity,
		IAuditSigningKeyProvider signingKeys,
		ITenantContext tenantContext,
		ILogger<PostgresAuditStore> logger,
		PostgresAuditExportOutbox? exportOutbox)
	{
		_actorIndex = new AuditActorIndex(signingKeys);
		_exportOutbox = exportOutbox;
		_options = options?.Value ?? throw new ArgumentNullException(nameof(options));
		_integrity = integrity ?? throw new ArgumentNullException(nameof(integrity));
		ArgumentNullException.ThrowIfNull(tenantContext);
		_tenantContext = tenantContext;
		_logger = logger ?? throw new ArgumentNullException(nameof(logger));

		if (string.IsNullOrEmpty(_options.ConnectionString))
		{
			throw new ArgumentException(
				$"'{nameof(PostgresAuditOptions)}.{nameof(PostgresAuditOptions.ConnectionString)}' is required. " +
				$"Configure it via services.Configure<{nameof(PostgresAuditOptions)}>(config.GetSection(\"PostgresAudit\")) " +
				"or set the ConnectionString property directly.",
				nameof(options));
		}

		ValidateSqlIdentifier(_options.SchemaName, nameof(PostgresAuditOptions.SchemaName));
		ValidateSqlIdentifier(_options.TableName, nameof(PostgresAuditOptions.TableName));
	}

	/// <summary>
	/// The tenant term as this table means it, with every spelling of "no tenant" — a NULL column, and the
	/// reserved sentinel — reconciled onto one value.
	/// </summary>
	/// <remarks>
	/// Composed into every statement that filters or groups on tenant, so the predicate a record is written
	/// under and the partitioning verification reads it back under cannot drift onto different notions of
	/// which rows share a chain. Binds <c>@UntenantedSentinel</c>.
	/// </remarks>
	private const string CanonicalTenantSql = "COALESCE(tenant_id, @UntenantedSentinel)";

	/// <summary>
	/// The application term as this table means it, with a null and an empty application name folded onto
	/// one value. Binds <c>@NoApplicationSentinel</c>.
	/// </summary>
	private const string CanonicalApplicationSql = "COALESCE(NULLIF(application_name, ''), @NoApplicationSentinel)";

	/// <summary>
	/// Adds the tenant scope to a query being built. This is the <strong>only</strong> place the tenant
	/// predicate is constructed, so a second read path cannot acquire a subtly different one.
	/// </summary>
	/// <param name="whereClauses">The clause list being built.</param>
	/// <param name="parameters">The parameter set being built.</param>
	/// <param name="tenantTerm">The tenant term to bind, or <see langword="null"/> for the ambient one.</param>
	/// <remarks>
	/// <c>COALESCE</c> is load-bearing: a bare <c>tenant_id = @TenantId</c> never matches a NULL-tenant row,
	/// so an untenanted caller would read nothing at all rather than its own rows. Every spelling of "no
	/// tenant" must name the same partition, and this is where they are reconciled.
	/// </remarks>
	private void AddTenantScope(List<string> whereClauses, DynamicParameters parameters, string? tenantTerm = null)
	{
		whereClauses.Add($"{CanonicalTenantSql} = @TenantId");
		parameters.Add("UntenantedSentinel", KeyedTenantPartition.Untenanted.TenantId);
		parameters.Add("TenantId", tenantTerm ?? ResolveTenantTerm());
	}

	/// <summary>
	/// Resolves the tenant term every read is confined to — a <em>scope</em> from ambient context, never a
	/// filter supplied by the caller.
	/// </summary>
	/// <returns>The ambient tenant identifier, or the reserved untenanted sentinel.</returns>
	/// <exception cref="TenantRequiredException">
	/// Multi-tenancy is registered but resolves no tenant — the read fails closed.
	/// </exception>
	private string ResolveTenantTerm()
	{
		var scope = CurrentTenantScope;

		return scope.TenantId;
	}

	/// <summary>
	/// Decides the tenant a row is written under and the chain partition its head is read from, which are always
	/// the same value.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Verification partitions the chain by the row's own tenant, so the head must be read from that same
	/// partition. Reading it from the ambient scope while writing the event's tenant forked the chain: a row
	/// logged for one tenant from another scope chained to the wrong head, and the next verification of that
	/// tenant reported tampering nobody did.
	/// </para>
	/// <para>
	/// Under an ambient tenant the row is written in THAT tenant's trail: an event naming no tenant takes it,
	/// and an event naming a different tenant is refused, because writing it would put a row into another
	/// tenant's trail. With no tenant in force the store isolates nothing, so the event's own tenant is its
	/// partition.
	/// </para>
	/// </remarks>
	private (AuditEvent Event, string ChainTenant) BindToAmbientTenant(AuditEvent auditEvent)
	{
		var ambient = ResolveTenantTerm();
		var supplied = KeyedTenantPartition.FromStoredValue(auditEvent.TenantId).TenantId;

		if (string.Equals(ambient, KeyedTenantPartition.Untenanted.TenantId, StringComparison.Ordinal))
		{
			return (auditEvent, supplied);
		}

		if (string.IsNullOrWhiteSpace(auditEvent.TenantId))
		{
			return (auditEvent with { TenantId = ambient }, ambient);
		}

		if (!string.Equals(supplied, ambient, StringComparison.Ordinal))
		{
			throw new InvalidOperationException(
				$"Audit event '{auditEvent.EventId}' names tenant '{auditEvent.TenantId}' but is being written from the "
				+ $"scope of '{ambient}'. Under a tenant scope an audit row is written in that tenant's trail; write it "
				+ "from within the scope of the tenant it belongs to.");
		}

		return (auditEvent, ambient);
	}

	/// <summary>
	/// Indicates whether a Postgres error is a unique-constraint violation (SQLSTATE 23505).
	/// </summary>
	/// <remarks>
	/// Used as an exception filter so only this one condition is translated. A broad catch would report
	/// an unrelated failure — a dropped connection, a timeout, a check constraint — as a duplicate, which
	/// is worse than not translating at all: the caller would be told the row exists when it does not.
	/// </remarks>
	private static bool IsUniqueViolation(PostgresException ex)
		=> string.Equals(ex.SqlState, PostgresErrorCodes.UniqueViolation, StringComparison.Ordinal);

	/// <inheritdoc />
	public Task<AuditEventId> StoreAsync(AuditEvent auditEvent, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(auditEvent);
		return StoreCoreAsync(auditEvent, auditEvent.ActorId, cancellationToken);
	}

	/// <inheritdoc />
	Task<AuditEventId> IAuditActorIndexedStore.StoreAsync(AuditEvent auditEvent, string indexedActorId, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(auditEvent);
		ArgumentNullException.ThrowIfNull(indexedActorId);
		return StoreCoreAsync(auditEvent, indexedActorId, cancellationToken);
	}

	private async Task<AuditEventId> StoreCoreAsync(AuditEvent auditEvent, string indexedActorId, CancellationToken cancellationToken)
	{
		var (boundEvent, chainTenant) = BindToAmbientTenant(auditEvent);
		auditEvent = boundEvent;

		// Indexed under the tenant the row is stored under, which is the tenant a scoped lookup names.
		var actorIndex = await _actorIndex.ComputeAsync(
			KeyedTenantPartition.FromStoredValue(auditEvent.TenantId).TenantId, indexedActorId, cancellationToken).ConfigureAwait(false);

		await using var connection = new NpgsqlConnection(_options.ConnectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		// Queues this process's own chained appends, so they do not race one another into the retry below.
		// It decides nothing about the chain: another application instance holds a different semaphore, and
		// what keeps the chain unforked across instances is the conditional insert in TryAppendToChainAsync.
		//
		// Unchained writes take no lock: with chaining off each record is signed against a null prior tag,
		// so there is no head to read and nothing to serialize against.
		var chained = _options.EnableHashChain;
		if (chained)
		{
			await _hashChainLock.WaitAsync(cancellationToken).ConfigureAwait(false);
		}

		try
		{
			// The head of the chain partition this record joins, scoped by tenant and application.
			var previousHash = chained
				? await GetChainHeadTagAsync(auditEvent.ApplicationName, chainTenant, cancellationToken).ConfigureAwait(false)
				: null;

			while (true)
			{
				var eventHash = await _integrity.ComputeTagAsync(
					AuditEventCanonicalizer.Canonicalize(auditEvent), previousHash, cancellationToken).ConfigureAwait(false);

				var parameters = BuildInsertParameters(auditEvent, actorIndex, previousHash, eventHash);
				var storedEvent = auditEvent with { PreviousEventHash = previousHash, EventHash = eventHash };

				long sequenceNumber;
				try
				{
					if (chained)
					{
						var attempt = await TryAppendToChainAsync(connection, parameters, storedEvent, chainTenant, cancellationToken)
							.ConfigureAwait(false);

						if (attempt.SequenceNumber is not { } appended)
						{
							// Another instance appended to this chain after its head was read here. Nothing
							// was written; the record is signed again over the head that instance left, and
							// offered again.
							previousHash = attempt.Head;
							continue;
						}

						sequenceNumber = appended;
					}
					else if (_exportOutbox is null || _exportOutbox.ExporterNames.Count == 0)
					{
						sequenceNumber = await connection.ExecuteScalarAsync<long>(
								new CommandDefinition(UnchainedInsertSql, parameters, commandTimeout: _options.CommandTimeoutSeconds,
									cancellationToken: cancellationToken))
							.ConfigureAwait(false);
					}
					else
					{
						sequenceNumber = await InsertWithExportIntentsAsync(
								connection, UnchainedInsertSql, parameters, storedEvent, _exportOutbox, cancellationToken)
							.ConfigureAwait(false);
					}
				}
				catch (PostgresException ex) when (IsUniqueViolation(ex))
				{
					// This method inserts; it does not upsert. A caller that re-stores an existing event id — the
					// shape a retried publisher produces — is making a mistake the shipped conformance contract
					// already names (StoreAsync_DuplicateId_ShouldThrowInvalidOperationException). The raw provider
					// type is the wrong way to tell them: it forces every consumer to reference Npgsql and know its
					// error codes just to catch a condition the abstraction already defines, and it is a driver type
					// the framework otherwise keeps behind IDataRequest. The filter is narrow on purpose — only a
					// unique violation is translated, so a connection failure, a timeout, or a constraint we did not
					// anticipate still surfaces unchanged rather than being reported as a duplicate.
					throw new InvalidOperationException(
						$"An audit event with id '{auditEvent.EventId}' already exists.", ex);
				}

				LogStoredAuditEvent(auditEvent.EventId, sequenceNumber);

				return new AuditEventId
				{
					EventId = auditEvent.EventId,
					SequenceNumber = sequenceNumber,
					EventHash = eventHash,
					RecordedAt = auditEvent.Timestamp
				};
			}
		}
		finally
		{
			if (chained)
			{
				_ = _hashChainLock.Release();
			}
		}
	}

	private const string InsertColumnsSql =
		@"(event_id, event_type, action, outcome, timestamp, actor_id, actor_id_hash, actor_id_hash_key_id, actor_type,
			 resource_id, resource_type, resource_classification, tenant_id, application_name,
			 correlation_id, session_id, ip_address, user_agent, reason, metadata,
			 previous_event_hash, event_hash)";

	private const string InsertValuesSql =
		@"@EventId, @EventType, @Action, @Outcome, @Timestamp, @ActorId, @ActorIdHash, @ActorIdHashKeyId, @ActorType,
			 @ResourceId, @ResourceType, @ResourceClassification, @TenantId, @ApplicationName::text,
			 @CorrelationId, @SessionId, @IpAddress, @UserAgent, @Reason, @Metadata::jsonb,
			 @PreviousEventHash::text, @EventHash";

	private string UnchainedInsertSql => $@"
			INSERT INTO {_options.FullyQualifiedTableName}
			{InsertColumnsSql}
			VALUES
			({InsertValuesSql})
			RETURNING sequence_number";

	/// <summary>
	/// Offers a record to its chain: names the partition as every read path names it, and hands the
	/// conditional insert to <see cref="PostgresAuditChainAppend"/>.
	/// </summary>
	private Task<PostgresAuditChainAppend.Attempt> TryAppendToChainAsync(
		NpgsqlConnection connection,
		DynamicParameters parameters,
		AuditEvent storedEvent,
		string chainTenant,
		CancellationToken cancellationToken)
	{
		var partition = new List<string>();
		AddTenantScope(partition, parameters, chainTenant);
		// The casts are load-bearing. A parameter that is null carries no type, and this command uses these
		// two both as inserted values and in comparisons; left to be inferred, the two uses disagree
		// whenever the column is not declared as text, and the command is refused.
		partition.Add($"{CanonicalApplicationSql} = COALESCE(NULLIF(@ApplicationName::text, ''), @NoApplicationSentinel)");
		parameters.Add("NoApplicationSentinel", string.Empty);

		return PostgresAuditChainAppend.TryAsync(
			connection,
			_options,
			_exportOutbox,
			parameters,
			storedEvent,
			chainTenant,
			string.Join(" AND ", partition),
			$"{InsertColumnsSql} SELECT {InsertValuesSql}",
			cancellationToken);
	}

	private static DynamicParameters BuildInsertParameters(
		AuditEvent auditEvent,
		(string KeyId, byte[] Hash) actorIndex,
		string? previousHash,
		string eventHash)
	{
		var parameters = new DynamicParameters();
		parameters.Add("EventId", auditEvent.EventId);
		parameters.Add("EventType", (int)auditEvent.EventType);
		parameters.Add("Action", auditEvent.Action);
		parameters.Add("Outcome", (int)auditEvent.Outcome);
		parameters.Add("Timestamp", auditEvent.Timestamp);
		parameters.Add("ActorId", auditEvent.ActorId);
		parameters.Add("ActorIdHash", actorIndex.Hash);
		parameters.Add("ActorIdHashKeyId", actorIndex.KeyId);
		parameters.Add("ActorType", auditEvent.ActorType);
		parameters.Add("ResourceId", auditEvent.ResourceId);
		parameters.Add("ResourceType", auditEvent.ResourceType);
		parameters.Add("ResourceClassification",
			auditEvent.ResourceClassification.HasValue ? (int)auditEvent.ResourceClassification.Value : null);
		// tenant_id is NOT NULL with the untenanted sentinel as its default, so the raw nullable cannot be
		// bound here: an event captured with no ambient tenant carries a null TenantId by design, and binding
		// it throws on every untenanted audit write.
		//
		// FromStoredValue rather than a null-coalesce because it is total over every value that cannot name a
		// real tenant — null, empty and whitespace all resolve to the sentinel. A bare `?? sentinel` would
		// satisfy NOT NULL while letting whitespace through and persisting a row that no tenant-scoped
		// predicate can match, which is the fail-open this column was made NOT NULL to prevent.
		parameters.Add("TenantId", KeyedTenantPartition.FromStoredValue(auditEvent.TenantId).TenantId);
		parameters.Add("ApplicationName", auditEvent.ApplicationName);
		parameters.Add("CorrelationId", auditEvent.CorrelationId);
		parameters.Add("SessionId", auditEvent.SessionId);
		parameters.Add("IpAddress", auditEvent.IpAddress);
		parameters.Add("UserAgent", auditEvent.UserAgent);
		parameters.Add("Reason", auditEvent.Reason);
		parameters.Add("Metadata", auditEvent.Metadata is not null
			? JsonSerializer.Serialize(
				auditEvent.Metadata,
				PostgresAuditJsonContext.Default.IReadOnlyDictionaryStringString)
			: null);
		parameters.Add("PreviousEventHash", previousHash);
		parameters.Add("EventHash", eventHash);
		return parameters;
	}

	/// <inheritdoc />
	public async Task<AuditEvent?> GetByIdAsync(string eventId, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrEmpty(eventId);

		await using var connection = new NpgsqlConnection(_options.ConnectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		// A lookup by primary key is still a tenant-scoped read. The identifier alone does not authorise the
		// row: without this predicate a caller holding an event id obtained from anywhere — a log line, an
		// export, a correlation trail — reads another tenant's audit record verbatim. Composed from the same
		// AddTenantScope every other read path uses, so the tenant term has exactly one definition per store.
		var whereClauses = new List<string> { "event_id = @EventId" };
		var parameters = new DynamicParameters();
		parameters.Add("@EventId", eventId);
		AddTenantScope(whereClauses, parameters);

		var sql = $@"
			SELECT event_id AS EventId, event_type AS EventType, action AS Action, outcome AS Outcome,
				   timestamp AS Timestamp, actor_id AS ActorId, actor_type AS ActorType,
				   resource_id AS ResourceId, resource_type AS ResourceType,
				   resource_classification AS ResourceClassification, tenant_id AS TenantId,
				   application_name AS ApplicationName, correlation_id AS CorrelationId,
				   session_id AS SessionId, ip_address AS IpAddress, user_agent AS UserAgent,
				   reason AS Reason, metadata AS Metadata,
				   previous_event_hash AS PreviousEventHash, event_hash AS EventHash
			FROM {_options.FullyQualifiedTableName}
			WHERE {string.Join(" AND ", whereClauses)}";

		var row = await connection.QuerySingleOrDefaultAsync<AuditEventRow>(
				new CommandDefinition(sql, parameters, commandTimeout: _options.CommandTimeoutSeconds,
					cancellationToken: cancellationToken))
			.ConfigureAwait(false);

		return row is null ? null : MapToAuditEvent(row);
	}

	/// <inheritdoc />
	public async Task<AuditPage> QueryAsync(AuditQuery query, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(query);

		await using var connection = new NpgsqlConnection(_options.ConnectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		var (whereClauses, parameters) = BuildQueryClauses(query, await ComputeQueryActorTermsAsync(connection, query, cancellationToken).ConfigureAwait(false));
		var partition = _tenantContext?.TenantId;
		var fingerprint = AuditPageTokenCodec.Fingerprint(query);

		long watermark;
		long cursorTicks = 0;
		long cursorSequence = 0;
		var hasCursor = query.PageToken is not null;

		if (hasCursor)
		{
			if (!AuditPageTokenCodec.TryOpen(
				query.PageToken,
				StoreIdentity,
				fingerprint,
				query.OrderByDescending,
				partition,
				out watermark,
				out cursorTicks,
				out cursorSequence))
			{
				throw new ArgumentException(
					"The page token does not belong to this enumeration. A token continues one query, in "
					+ "one direction, for one tenant, on the store that issued it, and is refused rather "
					+ "than silently answered when any of those differ. Begin a new enumeration with no "
					+ "token.",
					nameof(query));
			}
		}
		else
		{
			// THE WATERMARK CLOSES THE ENUMERATION SET at this first page: every later page is bounded by
			// the same ceiling, so records appended mid-enumeration are out of scope by construction
			// rather than missed. That is what lets an export state what it is complete as of, and lets a
			// later export return this set plus an enumerable delta.
			//
			// One extra scalar read, on the first page only. The known gap is stated in ARCHITECTURE.md:
			// sequence allocation is not commit ordering, so a record allocated below this ceiling but
			// committing after it is read may be omitted. Closing that needs a commit-ordered axis.
			var watermarkSql = $@"
				SELECT COALESCE(MAX(sequence_number), 0)
				FROM {_options.FullyQualifiedTableName}
				{(whereClauses.Count > 0 ? "WHERE " + string.Join(" AND ", whereClauses) : "")}";

			watermark = await connection.ExecuteScalarAsync<long>(
				new CommandDefinition(watermarkSql, parameters,
					commandTimeout: _options.CommandTimeoutSeconds,
					cancellationToken: cancellationToken)).ConfigureAwait(false);
		}

		var pageClauses = new List<string>(whereClauses) { "sequence_number <= @Watermark" };

		if (hasCursor)
		{
			// ROW-VALUE COMPARISON, because the cursor must name the same key the sort uses. Ordering is
			// timestamp-first with the sequence as tiebreaker, so a cursor on the sequence alone would skip
			// records whose timestamp sorts later but whose sequence is lower -- reachable whenever a writer
			// supplies an occurrence instant out of allocation order, which is the ordinary case for
			// anything queued, retried or batched. PostgreSQL compares row values lexicographically and can
			// use the composite index for it.
			pageClauses.Add(query.OrderByDescending
				? "(timestamp, sequence_number) < (@CursorTimestamp, @CursorSequence)"
				: "(timestamp, sequence_number) > (@CursorTimestamp, @CursorSequence)");

			parameters.Add("CursorTimestamp", new DateTimeOffset(cursorTicks, TimeSpan.Zero));
			parameters.Add("CursorSequence", cursorSequence);
		}

		var orderBy = query.OrderByDescending
			? "ORDER BY timestamp DESC, sequence_number DESC"
			: "ORDER BY timestamp ASC, sequence_number ASC";

		var sql = $@"
			SELECT event_id AS EventId, event_type AS EventType, action AS Action, outcome AS Outcome,
				   timestamp AS Timestamp, actor_id AS ActorId, actor_type AS ActorType,
				   resource_id AS ResourceId, resource_type AS ResourceType,
				   resource_classification AS ResourceClassification, tenant_id AS TenantId,
				   application_name AS ApplicationName, correlation_id AS CorrelationId,
				   session_id AS SessionId, ip_address AS IpAddress, user_agent AS UserAgent,
				   reason AS Reason, metadata AS Metadata,
				   previous_event_hash AS PreviousEventHash, event_hash AS EventHash,
				   sequence_number AS SequenceNumber
			FROM {_options.FullyQualifiedTableName}
			WHERE {string.Join(" AND ", pageClauses)}
			{orderBy}
			LIMIT @Limit";

		parameters.Add("Watermark", watermark);

		// One more row than asked for, so "is there another page" is OBSERVED rather than guessed.
		parameters.Add("Limit", query.MaxResults + 1);

		var rows = (await connection.QueryAsync<AuditEventRow>(
				new CommandDefinition(sql, parameters, commandTimeout: _options.CommandTimeoutSeconds,
					cancellationToken: cancellationToken))
			.ConfigureAwait(false)).ToList();

		var hasMore = rows.Count > query.MaxResults;
		var pageRows = hasMore ? rows.GetRange(0, query.MaxResults) : rows;
		var records = pageRows.Select(MapToAuditEvent).ToList();

		if (!hasMore || pageRows.Count == 0)
		{
			return new AuditPage(records, null);
		}

		var last = pageRows[^1];
		var nextToken = AuditPageTokenCodec.Format(
			StoreIdentity,
			fingerprint,
			query.OrderByDescending,
			partition,
			watermark,
			last.Timestamp.UtcTicks,
			last.SequenceNumber);

		return new AuditPage(records, nextToken);
	}

	/// <summary>
	/// Identity bound into page tokens, naming this store and the table it reads.
	/// </summary>
	/// <value>A stable identity for this store and table.</value>
	/// <remarks>
	/// Table-qualified rather than a bare provider name: two stores over different tables in one
	/// deployment issue sequences that mean different things, so a token from one must not open the other.
	/// </remarks>
	private string StoreIdentity => "postgres:" + _options.FullyQualifiedTableName;

	/// <inheritdoc />
	public async Task<long> CountAsync(AuditQuery query, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(query);

		await using var connection = new NpgsqlConnection(_options.ConnectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		var (whereClauses, parameters) = BuildQueryClauses(query, await ComputeQueryActorTermsAsync(connection, query, cancellationToken).ConfigureAwait(false));

		var sql = $@"
			SELECT COUNT(*)
			FROM {_options.FullyQualifiedTableName}
			{(whereClauses.Count > 0 ? "WHERE " + string.Join(" AND ", whereClauses) : "")}";

		return await connection.ExecuteScalarAsync<long>(
				new CommandDefinition(sql, parameters, commandTimeout: _options.CommandTimeoutSeconds,
					cancellationToken: cancellationToken))
			.ConfigureAwait(false);
	}

	/// <inheritdoc />
	public async Task<AuditIntegrityResult> VerifyChainIntegrityAsync(
		DateTimeOffset startDate,
		DateTimeOffset endDate,
		CancellationToken cancellationToken)
	{
		await using var connection = new NpgsqlConnection(_options.ConnectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		// Taken before the first read. Everything committed before this instant, at a position inside the
		// range read below, is in that range; the result says so, because the window the caller asked for
		// is not what a verification of a log that is being written examines.
		var coveredAsOf = DateTimeOffset.UtcNow;

		// Resolved once, before anything reads records, and then carried into every statement below. See
		// ReadRangeBoundsAsync for why re-deriving them per statement reports an intact trail as broken.
		var bounds = await ReadRangeBoundsAsync(connection, startDate, endDate, cancellationToken)
			.ConfigureAwait(false);
		if (bounds is null)
		{
			return AuditIntegrityResult.NoEventsInScope(startDate, endDate);
		}

		var (lowerBound, upperBound) = bounds.Value;

		// THE ORDER OF THE NEXT THREE READS IS THE GUARANTEE, and each is its own statement seeing the table
		// at its own instant. Within a chain partition the committed records, in sequence order, are always
		// an unbroken run of the chain, and a run only ever grows at its end (see TryAppendToChainAsync). So:
		//
		//   the record FOLLOWING the range is read first. If one is visible, every record it was written to
		//     follow was committed before it, and the range read after this cannot miss any of them;
		//   the RANGE is read second. Whatever it sees of a partition is that partition's whole run up to
		//     the upper bound as of this read, which includes everything the first read's record follows;
		//   the record PRECEDING the range is read last. A partition has a record in the range only once
		//     everything before it was committed, so by now its predecessor cannot change.
		//
		// Read in the other order -- range, then the record following it -- an append that had taken a
		// position inside the bounds and committed between the two reads leaves the walk holding a
		// following record that names a predecessor the range never contained, and a log that was merely
		// being written is reported as having records removed from its end.
		var successors = _options.EnableHashChain
			? await LoadChainSuccessorsAsync(connection, upperBound, cancellationToken).ConfigureAwait(false)
			: null;

		// Selected by sequence bounds rather than on the timestamp directly. Records are chained in write
		// order, so a record written between two in-range records but stamped outside them is still a link in
		// the chain; selecting on the timestamp alone would leave a hole indistinguishable from a deletion.
		var sql = $@"
			SELECT {IntegrityColumnsSql}, sequence_number AS SequenceNumber
			FROM {_options.FullyQualifiedTableName}
			WHERE sequence_number >= @LowerBound
			  AND sequence_number <= @UpperBound
			ORDER BY sequence_number ASC";

		var rows = await connection.QueryAsync<AuditEventRow>(
				new CommandDefinition(sql, new { LowerBound = lowerBound, UpperBound = upperBound },
					commandTimeout: _options.CommandTimeoutSeconds,
					cancellationToken: cancellationToken))
			.ConfigureAwait(false);

		var examined = rows.AsList();
		var events = examined.ConvertAll(MapToAuditEvent);
		if (events.Count == 0)
		{
			return AuditIntegrityResult.NoEventsInScope(startDate, endDate);
		}

		var partitions = await BuildVerificationPartitionsAsync(connection, events, lowerBound, successors, cancellationToken)
			.ConfigureAwait(false);

		var result = await AuditChainVerifier
			.VerifyAsync(_integrity, partitions, startDate, endDate, _options.EnableHashChain, cancellationToken)
			.ConfigureAwait(false);

		if (result.Outcome != AuditIntegrityOutcome.NoEventsInScope)
		{
			// The range was read in sequence order, so its ends are its first and last rows.
			result = result.WithCoverage(examined[0].SequenceNumber, examined[^1].SequenceNumber, coveredAsOf);
		}

		if (result.Outcome == AuditIntegrityOutcome.ViolationsDetected)
		{
			LogIntegrityViolationDetected(result.FirstViolationEventId!, result.ViolationDescription!);
		}
		else
		{
			LogIntegrityVerificationPassed(events.Count, startDate, endDate);
		}

		return result;
	}

	/// <summary>
	/// Reads the sequence-number edges of the verified window, once, for every statement the verification
	/// issues.
	/// </summary>
	/// <returns>The window's inclusive lower and upper sequence bounds, or <see langword="null"/> when no
	/// record falls inside it.</returns>
	/// <remarks>
	/// Read once and carried, rather than restated as a subquery in each statement. Sharing the query text
	/// shares the definition of the edge, not the edge: every statement that re-evaluates it observes the
	/// table at its own instant, so a record appended between two of them moves the edge underneath the
	/// verification. The record selection then holds one right edge while the successor lookup resolves
	/// against a later one, and the successor it returns was written to follow a record the selection never
	/// saw. Its stored prior tag names that record, the walk reaches the end of the range without it, and
	/// the chain is reported broken - a store that is merely busy accuses its own trail of having records
	/// removed from the end. Two longs read once cannot disagree with themselves.
	/// </remarks>
	private async Task<(long Lower, long Upper)?> ReadRangeBoundsAsync(
		NpgsqlConnection connection,
		DateTimeOffset startDate,
		DateTimeOffset endDate,
		CancellationToken cancellationToken)
	{
		var sql = $@"
			SELECT MIN(sequence_number) AS LowerBound, MAX(sequence_number) AS UpperBound
			FROM {_options.FullyQualifiedTableName}
			WHERE timestamp >= @StartDate AND timestamp <= @EndDate";

		var bounds = await connection.QuerySingleAsync<RangeBoundsRow>(
				new CommandDefinition(
					sql,
					new { StartDate = startDate, EndDate = endDate },
					commandTimeout: _options.CommandTimeoutSeconds,
					cancellationToken: cancellationToken))
			.ConfigureAwait(false);

		// Both aggregates are NULL over an empty window, and neither is NULL otherwise - MIN and MAX are
		// taken over the same rows - so the pair is present or absent together.
		return bounds.LowerBound is { } lower && bounds.UpperBound is { } upper ? (lower, upper) : null;
	}

	/// <summary>The verified window's sequence-number edges, as one row.</summary>
	private sealed class RangeBoundsRow
	{
		public long? LowerBound { get; set; }

		public long? UpperBound { get; set; }
	}

	/// <summary>
	/// The integrity-covered columns, in one place. The in-range records and the successor that pins the
	/// range's right edge must be canonicalized from identical projections; stating the list twice is how the
	/// two would come to differ, and a successor canonicalized from a narrower row fails to verify against an
	/// intact chain.
	/// </summary>
	private const string IntegrityColumnsSql =
		@"event_id AS EventId, event_type AS EventType, action AS Action, outcome AS Outcome,
		  timestamp AS Timestamp, actor_id AS ActorId, actor_type AS ActorType,
		  resource_id AS ResourceId, resource_type AS ResourceType,
		  resource_classification AS ResourceClassification, tenant_id AS TenantId,
		  application_name AS ApplicationName, correlation_id AS CorrelationId,
		  session_id AS SessionId, ip_address AS IpAddress, user_agent AS UserAgent,
		  reason AS Reason, metadata AS Metadata,
		  previous_event_hash AS PreviousEventHash, event_hash AS EventHash";

	/// <summary>
	/// Loads, for every chain partition, the tag of the record immediately preceding the verified window.
	/// </summary>
	/// <remarks>
	/// Without these a range slice is indistinguishable from a chain that begins at genesis, so records
	/// deleted from the front of the range would go unreported. A partition with no earlier record is absent
	/// from the result, which is how the caller learns its first in-range record genuinely is the genesis one.
	/// </remarks>
	private async Task<Dictionary<AuditChainKey, string?>> LoadChainAnchorsAsync(
		NpgsqlConnection connection,
		long lowerBound,
		CancellationToken cancellationToken)
	{
		var sql = $@"
			SELECT DISTINCT ON ({CanonicalTenantSql}, {CanonicalApplicationSql})
				   tenant_id AS TenantId, application_name AS ApplicationName, event_hash AS EventHash
			FROM {_options.FullyQualifiedTableName}
			WHERE sequence_number < @LowerBound
			ORDER BY {CanonicalTenantSql}, {CanonicalApplicationSql}, sequence_number DESC";

		var anchorRows = await connection.QueryAsync<ChainAnchorRow>(
				new CommandDefinition(
					sql,
					new
					{
						LowerBound = lowerBound,
						UntenantedSentinel = KeyedTenantPartition.Untenanted.TenantId,
						NoApplicationSentinel = string.Empty
					},
					commandTimeout: _options.CommandTimeoutSeconds,
					cancellationToken: cancellationToken))
			.ConfigureAwait(false);

		var anchors = new Dictionary<AuditChainKey, string?>();
		foreach (var anchor in anchorRows)
		{
			anchors[AuditChainKey.For(anchor.TenantId, anchor.ApplicationName)] = anchor.EventHash;
		}

		return anchors;
	}

	/// <summary>
	/// Loads, for every chain partition, the record immediately following the verified window.
	/// </summary>
	/// <remarks>
	/// This is the right edge, and it is the mirror of the anchor. Delete records from the end of a range and
	/// the survivors still chain perfectly to one another and to the anchor: the loop holds, and nothing in
	/// the examined records mentions the removed suffix, so there is nothing left inside the range to detect.
	/// The record that follows the range is the only one still carrying the tag of what was there, and its
	/// keyed MAC cannot be recomputed without the signing key. A partition whose range runs to the end of its
	/// chain has no successor and is absent from the result — that case is the trail's irreducible blind spot
	/// and needs an attestation kept where the audit writer cannot reach it.
	/// </remarks>
	private async Task<Dictionary<AuditChainKey, AuditEvent>> LoadChainSuccessorsAsync(
		NpgsqlConnection connection,
		long upperBound,
		CancellationToken cancellationToken)
	{
		var sql = $@"
			SELECT DISTINCT ON ({CanonicalTenantSql}, {CanonicalApplicationSql})
				   {IntegrityColumnsSql}
			FROM {_options.FullyQualifiedTableName}
			WHERE sequence_number > @UpperBound
			ORDER BY {CanonicalTenantSql}, {CanonicalApplicationSql}, sequence_number ASC";

		var successorRows = await connection.QueryAsync<AuditEventRow>(
				new CommandDefinition(
					sql,
					new
					{
						UpperBound = upperBound,
						UntenantedSentinel = KeyedTenantPartition.Untenanted.TenantId,
						NoApplicationSentinel = string.Empty
					},
					commandTimeout: _options.CommandTimeoutSeconds,
					cancellationToken: cancellationToken))
			.ConfigureAwait(false);

		var successors = new Dictionary<AuditChainKey, AuditEvent>();
		foreach (var row in successorRows)
		{
			var successor = MapToAuditEvent(row);
			successors[AuditChainKey.For(successor.TenantId, successor.ApplicationName)] = successor;
		}

		return successors;
	}

	/// <summary>
	/// Builds the partitions <see cref="AuditChainVerifier"/> walks, honoring what the write path actually
	/// did.
	/// </summary>
	/// <remarks>
	/// <para>
	/// With hash chaining enabled, <see cref="StoreAsync"/> carries each record's tag forward as the next
	/// record's prior tag, so linkage (D2) is meaningful and is verified across the whole partition.
	/// </para>
	/// <para>
	/// With hash chaining <b>disabled</b>, <see cref="StoreAsync"/> signs every record independently with a
	/// null prior tag — there is no chain, by the store's own configuration. Asserting linkage anyway (the
	/// enabled path's grouped, tag-carried-forward partitions) would carry each record's tag forward as the
	/// next one's <em>expected</em> prior tag regardless, and report an untouched trail as tampered, because
	/// nothing was ever chained to break. Each record is instead verified as its own single-record
	/// partition, asserting only what the write path established: that record's own content integrity (D1)
	/// against the null prior tag it was actually signed with. Deletion, insertion, and reordering are
	/// undetectable while chaining is disabled — that is the configuration's tradeoff, not a defect in this
	/// verification, and it is why <see cref="PostgresAuditOptions.EnableHashChain"/> exists as an explicit
	/// opt-out rather than being silently assumed.
	/// </para>
	/// </remarks>
	private async Task<List<AuditChainPartition>> BuildVerificationPartitionsAsync(
		NpgsqlConnection connection,
		List<AuditEvent> events,
		long lowerBound,
		Dictionary<AuditChainKey, AuditEvent>? successors,
		CancellationToken cancellationToken)
	{
		if (successors is null)
		{
			return events
				.ConvertAll(e => AuditChainPartition.FromList(anchorPriorTag: null, events: [e], successor: null));
		}

		var anchors = await LoadChainAnchorsAsync(connection, lowerBound, cancellationToken).ConfigureAwait(false);
		return BuildChainPartitions(events, anchors, successors);
	}

	/// <summary>
	/// Groups the window's records into the chain partitions they were written under, preserving write order
	/// within each.
	/// </summary>
	/// <remarks>
	/// The grouping key must match the one the write path chains over — tenant and application. Verifying
	/// without it compares each record against whichever record happens to sit next to it in the global
	/// sequence, which on an estate holding more than one tenant or application is a record from a different
	/// chain, and reports an intact trail as tampered.
	/// </remarks>
	private static List<AuditChainPartition> BuildChainPartitions(
		List<AuditEvent> orderedEvents,
		Dictionary<AuditChainKey, string?> anchors,
		Dictionary<AuditChainKey, AuditEvent> successors)
	{
		var grouped = new Dictionary<AuditChainKey, List<AuditEvent>>();
		var order = new List<AuditChainKey>();

		foreach (var auditEvent in orderedEvents)
		{
			var key = AuditChainKey.For(auditEvent.TenantId, auditEvent.ApplicationName);
			if (!grouped.TryGetValue(key, out var bucket))
			{
				bucket = [];
				grouped[key] = bucket;
				order.Add(key);
			}

			bucket.Add(auditEvent);
		}

		var partitions = new List<AuditChainPartition>(order.Count);
		foreach (var key in order)
		{
			_ = anchors.TryGetValue(key, out var anchorPriorTag);
			_ = successors.TryGetValue(key, out var successor);
			partitions.Add(AuditChainPartition.FromList(anchorPriorTag, grouped[key], successor));
		}

		return partitions;
	}

	/// <summary>A chain partition's key together with the tag of its last record before the verified window.</summary>
	private sealed class ChainAnchorRow
	{
		public string? TenantId { get; set; }

		public string? ApplicationName { get; set; }

		public string? EventHash { get; set; }
	}

	/// <inheritdoc />
	public async Task<AuditEvent?> GetLastEventAsync(CancellationToken cancellationToken)
	{
		return await GetLastEventInternalAsync(applicationName: null, cancellationToken).ConfigureAwait(false);
	}

	/// <inheritdoc />
	public async Task<int> PurgeExpiredAsync(DateTimeOffset cutoff, CancellationToken cancellationToken) =>
		// Estate-wide: no tenant fragment. This is the ONLY way to express an unscoped purge on this store,
		// and it is reachable only by naming this method -- never by omitting or widening an argument to the
		// tenant-scoped one. The empty fragment is supplied here, at the site whose name declares the intent.
		await PurgeCoreAsync(cutoff, tenant: null, cancellationToken).ConfigureAwait(false);

	/// <inheritdoc />
	public async Task<int> PurgeTenantAsync(
		DateTimeOffset cutoff,
		KeyedTenantPartition tenant,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(tenant);

		return await PurgeCoreAsync(cutoff, tenant, cancellationToken).ConfigureAwait(false);
	}

	/// <summary>
	/// Inserts the row and its export intents in one transaction: an intent never exists for a row that was not
	/// stored, and a stored row is never left without its intents.
	/// </summary>
	private async Task<long> InsertWithExportIntentsAsync(
		NpgsqlConnection connection,
		string insertSql,
		DynamicParameters parameters,
		AuditEvent storedEvent,
		PostgresAuditExportOutbox outbox,
		CancellationToken cancellationToken)
	{
		var enqueue = outbox.BuildEnqueue(storedEvent, parameters);
		await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
		var sequenceNumber = await connection.ExecuteScalarAsync<long>(
				new CommandDefinition(insertSql, parameters, transaction, _options.CommandTimeoutSeconds,
					cancellationToken: cancellationToken))
			.ConfigureAwait(false);
		_ = await connection.ExecuteAsync(
				new CommandDefinition(enqueue, parameters, transaction, _options.CommandTimeoutSeconds,
					cancellationToken: cancellationToken))
			.ConfigureAwait(false);
		await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
		return sequenceNumber;
	}

	/// <summary>
	/// Deletes the export intents of the events a purge removes, in the purge's own statement: each intent carries
	/// a full copy of its event, so leaving it would keep purged data, and an intent for a purged row would export
	/// a record the store no longer holds.
	/// </summary>
	private string PurgeExportIntentsSql => _exportOutbox is null
		? string.Empty
		: $@",
			purged_intents AS (
				DELETE FROM {_exportOutbox.Table} x
				USING expired e
				WHERE x.event_id = e.event_id
			)";

	/// <summary>
	/// Shared body of both purge members. The tenant fragment is DERIVED from <paramref name="tenant"/> here
	/// rather than passed alongside it, mirroring <c>SqlServerAuditStore.PurgeCoreAsync</c>: two independently
	/// supplied arguments that had to agree once let a tenant-scoped call whose fragment was empty silently
	/// delete every tenant's rows, and a single derived value makes that state unrepresentable.
	/// </summary>
	/// <param name="cutoff">Events older than this instant are removed.</param>
	/// <param name="tenant">
	/// The partition to confine the purge to, or <see langword="null"/> for the estate-wide retention sweep.
	/// The null is written at exactly one named entry point (<c>PurgeExpiredAsync</c>) and cannot arrive by
	/// omission: this parameter has no default.
	/// </param>
	/// <param name="cancellationToken">The cancellation token.</param>
	/// <returns>The number of audit events removed.</returns>
	private async Task<int> PurgeCoreAsync(
		DateTimeOffset cutoff,
		KeyedTenantPartition? tenant,
		CancellationToken cancellationToken)
	{
		// NULL-safe by necessity: a bare tenant_id = @TenantId never matches a row whose tenant column is
		// NULL, so every row written before this table had a tenant column would be unpurgeable -- retained
		// past policy, invisibly. Folding NULL onto the reserved sentinel is how the keyed partition type
		// defines a stored value that cannot name a real tenant. Mirrors CanonicalTenantSql above; not reused
		// directly because that helper also binds UntenantedSentinel/TenantId into a shared DynamicParameters
		// builder this method does not use.
		var tenantPredicate = tenant is null
			? string.Empty
			: "\n\t\t\t  AND COALESCE(tenant_id, @UntenantedSentinel) = @TenantId";

		await using var connection = new NpgsqlConnection(_options.ConnectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		// No annotation cascade: unlike SqlServer, this package ships no Postgres-specific audit-annotation
		// store (IAuditAnnotationStore's only durable implementation is SqlServerAuditAnnotationStore), so
		// there is nothing here that can reference event_id and become orphaned by this delete. If a Postgres
		// annotation store is ever added, its cascade belongs in this statement, in the same transaction as
		// the event delete -- see SqlServerAuditStore.PurgeCoreAsync for why that must not be a separate step.
		//
		// ctid-subquery batching is the Postgres equivalent of SQL Server's DELETE TOP (@BatchSize): Postgres
		// has no LIMIT on a bare DELETE, so the batch is selected by an inner query and the outer DELETE
		// matches on physical row identity. The WITH ... RETURNING form runs as one statement, so Postgres's
		// own implicit per-statement transaction makes the delete and the count atomic without an explicit
		// BEGIN/COMMIT.
		var sql = $@"
			WITH expired AS (
				DELETE FROM {_options.FullyQualifiedTableName}
				WHERE ctid IN (
					SELECT ctid FROM {_options.FullyQualifiedTableName}
					WHERE timestamp < @CutoffDate{tenantPredicate}
					ORDER BY ctid
					LIMIT @BatchSize
				)
				RETURNING event_id
			){PurgeExportIntentsSql}
			SELECT COUNT(*) FROM expired;";

		var totalDeleted = 0;
		int deleted;

		do
		{
			deleted = await connection.ExecuteScalarAsync<int>(
					new CommandDefinition(
						sql,
						new
						{
							BatchSize = _options.Retention.CleanupBatchSize,
							CutoffDate = cutoff,
							// Bound unconditionally. Dapper ignores parameters the statement does not
							// reference, so the estate-wide path simply never uses these -- the alternative
							// (branching the parameter set) would give the two paths two shapes to diverge in.
							TenantId = tenant?.TenantId,
							UntenantedSentinel = KeyedTenantPartition.Untenanted.TenantId,
						},
						commandTimeout: _options.CommandTimeoutSeconds,
						cancellationToken: cancellationToken))
				.ConfigureAwait(false);

			totalDeleted += deleted;

			if (deleted > 0)
			{
				LogDeletedExpiredEvents(deleted, cutoff);
			}
		} while (deleted == _options.Retention.CleanupBatchSize);

		return totalDeleted;
	}

	/// <inheritdoc />
	public void Dispose()
	{
		if (!_disposed)
		{
			_hashChainLock.Dispose();
			_disposed = true;
		}
	}

	/// <summary>
	/// Reads the tag at the head of the chain partition a record is about to be appended to.
	/// </summary>
	/// <param name="applicationName">The application the record belongs to, or <see langword="null"/>/empty for none.</param>
	/// <param name="chainTenant">The tenant partition the record is written under, which is the chain it joins.</param>
	/// <param name="cancellationToken">A token to cancel the operation.</param>
	/// <returns>The head record's tag, or <see langword="null"/> when the partition is empty.</returns>
	/// <remarks>
	/// Distinct from the last-event query, which deliberately spans applications. The application term is
	/// applied unconditionally here, with every spelling of "no application" folded onto one value, so that
	/// each record joins exactly one chain. Omitting the term for a record carrying no application name
	/// would chain it to whichever record was written last across all applications, interleaving two chains
	/// that verification must later separate — and no grouping on read can recover a partition the write
	/// never kept apart.
	/// </remarks>
	private async Task<string?> GetChainHeadTagAsync(string? applicationName, string chainTenant, CancellationToken cancellationToken)
	{
		await using var connection = new NpgsqlConnection(_options.ConnectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		var whereClauses = new List<string>();
		var parameters = new DynamicParameters();

		AddTenantScope(whereClauses, parameters, chainTenant);

		whereClauses.Add($"{CanonicalApplicationSql} = COALESCE(NULLIF(@ApplicationName, ''), @NoApplicationSentinel)");
		parameters.Add("ApplicationName", applicationName);
		parameters.Add("NoApplicationSentinel", string.Empty);

		var sql = $@"
			SELECT event_hash
			FROM {_options.FullyQualifiedTableName}
			WHERE {string.Join(" AND ", whereClauses)}
			ORDER BY sequence_number DESC
			LIMIT 1";

		return await connection.ExecuteScalarAsync<string?>(
				new CommandDefinition(sql, parameters, commandTimeout: _options.CommandTimeoutSeconds,
					cancellationToken: cancellationToken))
			.ConfigureAwait(false);
	}

	private async Task<AuditEvent?> GetLastEventInternalAsync(
		string? applicationName,
		CancellationToken cancellationToken)
	{
		await using var connection = new NpgsqlConnection(_options.ConnectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		var whereClauses = new List<string>();
		var parameters = new DynamicParameters();

		// SECURITY: scope, not filter — bound unconditionally from ambient context. The interface no
		// longer accepts a caller-supplied tenant id at all (it was never consulted here even when it
		// did: passing null previously widened this read to every tenant), so the scoping belief the
		// parameter invited is now unformable.
		AddTenantScope(whereClauses, parameters);

		if (!string.IsNullOrEmpty(applicationName))
		{
			whereClauses.Add("application_name = @ApplicationName");
			parameters.Add("ApplicationName", applicationName);
		}

		var whereClause = whereClauses.Count > 0
			? "WHERE " + string.Join(" AND ", whereClauses)
			: "";

		var sql = $@"
			SELECT event_id AS EventId, event_type AS EventType, action AS Action, outcome AS Outcome,
				   timestamp AS Timestamp, actor_id AS ActorId, actor_type AS ActorType,
				   resource_id AS ResourceId, resource_type AS ResourceType,
				   resource_classification AS ResourceClassification, tenant_id AS TenantId,
				   application_name AS ApplicationName, correlation_id AS CorrelationId,
				   session_id AS SessionId, ip_address AS IpAddress, user_agent AS UserAgent,
				   reason AS Reason, metadata AS Metadata,
				   previous_event_hash AS PreviousEventHash, event_hash AS EventHash
			FROM {_options.FullyQualifiedTableName}
			{whereClause}
			ORDER BY sequence_number DESC
			LIMIT 1";

		var row = await connection.QuerySingleOrDefaultAsync<AuditEventRow>(
				new CommandDefinition(sql, parameters, commandTimeout: _options.CommandTimeoutSeconds,
					cancellationToken: cancellationToken))
			.ConfigureAwait(false);

		return row is null ? null : MapToAuditEvent(row);
	}

	/// <summary>
	/// Computes the (key id, index) pairs a query's actor filter is matched against, under the tenant the read is
	/// scoped to: one pair for every signing key the stored rows were indexed under.
	/// </summary>
	private async ValueTask<IReadOnlyList<(string KeyId, byte[] Hash)>?> ComputeQueryActorTermsAsync(
		NpgsqlConnection connection, AuditQuery query, CancellationToken cancellationToken)
	{
		if (string.IsNullOrEmpty(query.ActorId))
		{
			return null;
		}

		// Every key any row was indexed under, across tenants: key ids are not tenant data, and a key that only
		// another tenant's rows name costs one extra hash term, never a wrong answer.
		var keyIds = (await connection.QueryAsync<string>(
				new CommandDefinition(
					$"SELECT DISTINCT actor_id_hash_key_id FROM {_options.FullyQualifiedTableName} WHERE actor_id_hash_key_id IS NOT NULL",
					commandTimeout: _options.CommandTimeoutSeconds,
					cancellationToken: cancellationToken))
			.ConfigureAwait(false)).ToArray();

		return await _actorIndex.ComputeLookupTermsAsync(keyIds, ResolveTenantTerm(), query.ActorId, cancellationToken)
			.ConfigureAwait(false);
	}

	/// <inheritdoc />
	async Task<bool> IAuditActorIndexedStore.HasUnindexedActorsAsync(CancellationToken cancellationToken)
	{
		var whereClauses = new List<string> { "actor_id_hash_key_id IS NULL", "actor_id_hash IS NULL" };
		var parameters = new DynamicParameters();
		AddTenantScope(whereClauses, parameters);

		await using var connection = new NpgsqlConnection(_options.ConnectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
		return await connection.ExecuteScalarAsync<int>(
				new CommandDefinition(
					$"SELECT CASE WHEN EXISTS (SELECT 1 FROM {_options.FullyQualifiedTableName} WHERE {string.Join(" AND ", whereClauses)}) THEN 1 ELSE 0 END",
					parameters,
					commandTimeout: _options.CommandTimeoutSeconds,
					cancellationToken: cancellationToken))
			.ConfigureAwait(false) == 1;
	}

	/// <inheritdoc />
	async Task<IReadOnlyList<AuditEvent>> IAuditActorIndexedStore.ReadUnindexedActorsAsync(int maxRecords, CancellationToken cancellationToken)
	{
		await using var connection = new NpgsqlConnection(_options.ConnectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
		var rows = await connection.QueryAsync<AuditEventRow>(
				new CommandDefinition(
					$"SELECT {IntegrityColumnsSql} FROM {_options.FullyQualifiedTableName} "
					+ "WHERE actor_id_hash_key_id IS NULL AND actor_id_hash IS NULL ORDER BY sequence_number LIMIT @Max",
					new { Max = maxRecords },
					commandTimeout: _options.CommandTimeoutSeconds,
					cancellationToken: cancellationToken))
			.ConfigureAwait(false);
		return [.. rows.Select(MapToAuditEvent)];
	}

	/// <inheritdoc />
	async Task<bool> IAuditActorIndexedStore.IndexActorAsync(AuditEvent auditEvent, string indexedActorId, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(auditEvent);
		var (keyId, hash) = await _actorIndex.ComputeAsync(
			KeyedTenantPartition.FromStoredValue(auditEvent.TenantId).TenantId, indexedActorId, cancellationToken).ConfigureAwait(false);

		var parameters = new DynamicParameters();
		parameters.Add("EventId", auditEvent.EventId);
		parameters.Add("ActorIdHash", hash);
		parameters.Add("ActorIdHashKeyId", keyId);

		await using var connection = new NpgsqlConnection(_options.ConnectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
		return await connection.ExecuteAsync(
				new CommandDefinition(
					$"UPDATE {_options.FullyQualifiedTableName} SET actor_id_hash = @ActorIdHash, actor_id_hash_key_id = @ActorIdHashKeyId "
					+ "WHERE event_id = @EventId AND actor_id_hash IS NULL",
					parameters,
					commandTimeout: _options.CommandTimeoutSeconds,
					cancellationToken: cancellationToken))
			.ConfigureAwait(false) == 1;
	}

	/// <inheritdoc />
	Task<int> IAuditActorIndexMaintenance.ReindexActorsAsync(CancellationToken cancellationToken) =>
		new AuditActorReindexer(this, static (stored, _) => ValueTask.FromResult(stored.ActorId)).ReindexActorsAsync(cancellationToken);

	private (List<string> WhereClauses, DynamicParameters Parameters) BuildQueryClauses(
		AuditQuery query, IReadOnlyList<(string KeyId, byte[] Hash)>? actorTerms)
	{
		var whereClauses = new List<string>();
		var parameters = new DynamicParameters();

		if (query.StartDate.HasValue)
		{
			whereClauses.Add("timestamp >= @StartDate");
			parameters.Add("StartDate", query.StartDate.Value);
		}

		if (query.EndDate.HasValue)
		{
			whereClauses.Add("timestamp <= @EndDate");
			parameters.Add("EndDate", query.EndDate.Value);
		}

		if (query.EventTypes is { Count: > 0 })
		{
			whereClauses.Add("event_type = ANY(@EventTypes)");
			parameters.Add("EventTypes", query.EventTypes.Select(e => (int)e).ToArray());
		}

		if (query.Outcomes is { Count: > 0 })
		{
			whereClauses.Add("outcome = ANY(@Outcomes)");
			parameters.Add("Outcomes", query.Outcomes.Select(o => (int)o).ToArray());
		}

		if (actorTerms is not null)
		{
			// Through the index, which is what makes an encrypted actor findable: one (key, hash) pair per signing
			// key the rows were indexed under, so a rotation does not hide the rows indexed before it. A row written
			// before the index existed carries neither and a plaintext actor id, so it is matched on that instead.
			var terms = new List<string>(actorTerms.Count + 1);
			for (var i = 0; i < actorTerms.Count; i++)
			{
				terms.Add($"(actor_id_hash_key_id = @ActorIdHashKeyId{i} AND actor_id_hash = @ActorIdHash{i})");
				parameters.Add($"ActorIdHashKeyId{i}", actorTerms[i].KeyId);
				parameters.Add($"ActorIdHash{i}", actorTerms[i].Hash);
			}

			terms.Add("(actor_id_hash_key_id IS NULL AND actor_id_hash IS NULL AND actor_id = @ActorId)");
			whereClauses.Add("(" + string.Join(" OR ", terms) + ")");
			parameters.Add("ActorId", query.ActorId);
		}

		if (!string.IsNullOrEmpty(query.ResourceId))
		{
			whereClauses.Add("resource_id = @ResourceId");
			parameters.Add("ResourceId", query.ResourceId);
		}

		if (!string.IsNullOrEmpty(query.ResourceType))
		{
			whereClauses.Add("resource_type = @ResourceType");
			parameters.Add("ResourceType", query.ResourceType);
		}

		if (query.MinimumClassification.HasValue)
		{
			whereClauses.Add("resource_classification >= @MinClassification");
			parameters.Add("MinClassification", (int)query.MinimumClassification.Value);
		}

		// SECURITY: the tenant term is a SCOPE taken from ambient context, added unconditionally.
		// query.TenantId is deliberately not consulted — omitting it returned every tenant's audit
		// events, and naming another tenant returned theirs.
		AddTenantScope(whereClauses, parameters);

		if (!string.IsNullOrEmpty(query.ApplicationName))
		{
			whereClauses.Add("application_name = @ApplicationName");
			parameters.Add("ApplicationName", query.ApplicationName);
		}

		if (!string.IsNullOrEmpty(query.CorrelationId))
		{
			whereClauses.Add("correlation_id = @CorrelationId");
			parameters.Add("CorrelationId", query.CorrelationId);
		}

		if (!string.IsNullOrEmpty(query.Action))
		{
			whereClauses.Add("action = @Action");
			parameters.Add("Action", query.Action);
		}

		if (!string.IsNullOrEmpty(query.IpAddress))
		{
			whereClauses.Add("ip_address = @IpAddress");
			parameters.Add("IpAddress", query.IpAddress);
		}

		return (whereClauses, parameters);
	}


	private static AuditEvent MapToAuditEvent(AuditEventRow row)
	{
		return new AuditEvent
		{
			EventId = row.EventId,
			EventType = (AuditEventType)row.EventType,
			Action = row.Action,
			Outcome = (AuditOutcome)row.Outcome,
			Timestamp = row.Timestamp,
			ActorId = row.ActorId,
			ActorType = row.ActorType,
			ResourceId = row.ResourceId,
			ResourceType = row.ResourceType,
			ResourceClassification = row.ResourceClassification.HasValue
				? (DataClassification)row.ResourceClassification.Value
				: null,
			TenantId = AuditChainKey.SignedTenantId(row.TenantId),
			ApplicationName = row.ApplicationName,
			CorrelationId = row.CorrelationId,
			SessionId = row.SessionId,
			IpAddress = row.IpAddress,
			UserAgent = row.UserAgent,
			Reason = row.Reason,
			Metadata = string.IsNullOrEmpty(row.Metadata)
				? null
				: JsonSerializer.Deserialize(
					row.Metadata,
					PostgresAuditJsonContext.Default.DictionaryStringString),
			PreviousEventHash = row.PreviousEventHash,
			EventHash = row.EventHash
		};
	}

	private static void ValidateSqlIdentifier(string identifier, string parameterName)
	{
		if (!SqlIdentifierRegex().IsMatch(identifier))
		{
			throw new ArgumentException(
				$"SQL identifier '{parameterName}' contains invalid characters. Only alphanumeric characters and underscores are allowed.",
				parameterName);
		}
	}

	[GeneratedRegex(@"^[a-zA-Z0-9_]+$")]
	private static partial Regex SqlIdentifierRegex();

	[LoggerMessage(LogLevel.Debug, "Stored audit event {EventId} with sequence {SequenceNumber}")]
	private partial void LogStoredAuditEvent(string eventId, long sequenceNumber);

	[LoggerMessage(LogLevel.Warning, "Audit integrity violation detected at event {EventId}: {Description}")]
	private partial void LogIntegrityViolationDetected(string eventId, string description);

	[LoggerMessage(LogLevel.Information,
		"Integrity verification passed for {EventCount} events from {StartDate} to {EndDate}")]
	private partial void LogIntegrityVerificationPassed(
		int eventCount,
		DateTimeOffset startDate,
		DateTimeOffset endDate);

	[LoggerMessage(LogLevel.Information, "Deleted {Count} audit events older than {CutoffDate}")]
	private partial void LogDeletedExpiredEvents(int count, DateTimeOffset cutoffDate);

	[System.Diagnostics.CodeAnalysis.SuppressMessage(
		"Performance",
		"CA1812:Avoid uninstantiated internal classes",
		Justification = "Dapper materializes rows via reflection.")]
	private sealed class AuditEventRow
	{
		/// <summary>Gets the row sequence. Selected so a page token can name where the page ended.</summary>
		public long SequenceNumber { get; init; }

		public string EventId { get; init; } = string.Empty;
		public int EventType { get; init; }
		public string Action { get; init; } = string.Empty;
		public int Outcome { get; init; }
		public DateTimeOffset Timestamp { get; init; }
		public string ActorId { get; init; } = string.Empty;
		public string? ActorType { get; init; }
		public string? ResourceId { get; init; }
		public string? ResourceType { get; init; }
		public int? ResourceClassification { get; init; }
		public string? TenantId { get; init; }
		public string? ApplicationName { get; init; }
		public string? CorrelationId { get; init; }
		public string? SessionId { get; init; }
		public string? IpAddress { get; init; }
		public string? UserAgent { get; init; }
		public string? Reason { get; init; }
		public string? Metadata { get; init; }
		public string? PreviousEventHash { get; init; }
		public string? EventHash { get; init; }
	}
}
