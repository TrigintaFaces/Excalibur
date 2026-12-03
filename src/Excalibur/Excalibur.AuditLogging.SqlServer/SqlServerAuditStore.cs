// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.Json;
using System.Text.RegularExpressions;

using Dapper;

using Excalibur.Compliance;
using Excalibur.Dispatch;

using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Excalibur.AuditLogging.SqlServer;

/// <summary>
/// SQL Server implementation of <see cref="IAuditStore"/> using Dapper.
/// </summary>
/// <remarks>
/// <para>
/// This implementation provides:
/// - Hash-chain integrity for tamper detection
/// - Retention policy enforcement
/// - Batch insert support for high-throughput scenarios
/// - Optimized indexes for compliance queries
/// </para>
/// </remarks>
internal sealed partial class SqlServerAuditStore : IAuditStore, IDurableAuditStore, IAuditPurgeCapability, IAuditActorIndexedStore, IAuditActorIndexMaintenance, IDisposable
{
	private readonly SqlServerAuditOptions _options;
	private readonly IAuditIntegrityStrategy _integrity;
	private readonly AuditActorIndex _actorIndex;

	// Retention must delete an event's annotations in the same transaction as the event itself (see
	// PurgeExpiredAsync). The annotation table's identity is owned by SqlServerAuditAnnotationStoreOptions
	// and is CONSUMED here rather than re-declared: two independently-configured names for one table would let
	// a consumer who renames it fix one site and silently leave the other pointing at nothing.
	private readonly string _annotationsTableName;

	private readonly ITenantContext _tenantContext;
	/// <summary>
	/// Gets the tenant term this store runs under, resolved in one place so every statement it builds binds
	/// the same value. The context is a required dependency, so the term is decided identically on every
	/// path: the store cannot resolve one partition on write and a different one on read.
	/// </summary>
	private TenantScope CurrentTenantScope =>
		TenantScope.FromContext(_tenantContext);

	private readonly ILogger<SqlServerAuditStore> _logger;

	// Present only when durable export is registered. The intents it writes commit or roll back with the row.
	private readonly SqlServerAuditExportOutbox? _exportOutbox;
	private readonly SemaphoreSlim _hashChainLock = new(1, 1);
	private volatile bool _disposed;

	/// <summary>
	/// Initializes a new instance of the <see cref="SqlServerAuditStore"/> class.
	/// </summary>
	public SqlServerAuditStore(
		IOptions<SqlServerAuditOptions> options,
		IOptions<SqlServerAuditAnnotationStoreOptions> annotationOptions,
		IAuditIntegrityStrategy integrity,
		IAuditSigningKeyProvider signingKeys,
		ITenantContext tenantContext,
		ILogger<SqlServerAuditStore> logger,
		SqlServerAuditExportOutbox? exportOutbox = null)
	{
		_actorIndex = new AuditActorIndex(signingKeys);
		_options = options?.Value ?? throw new ArgumentNullException(nameof(options));
		_exportOutbox = exportOutbox;
		ArgumentNullException.ThrowIfNull(annotationOptions);
		_integrity = integrity ?? throw new ArgumentNullException(nameof(integrity));
		ArgumentNullException.ThrowIfNull(tenantContext);
		_tenantContext = tenantContext;
		_logger = logger ?? throw new ArgumentNullException(nameof(logger));

		if (string.IsNullOrEmpty(_options.ConnectionString))
		{
			throw new ArgumentException(Resources.SqlServerAuditStore_ConnectionStringRequired, nameof(options));
		}

		ValidateSqlIdentifier(_options.SchemaName, nameof(SqlServerAuditOptions.SchemaName));
		ValidateSqlIdentifier(_options.TableName, nameof(SqlServerAuditOptions.TableName));

		// Validated on the same path as this store's own identifiers: the annotation table name is
		// interpolated into the retention statement, so it is subject to the identical injection guard.
		var annotations = annotationOptions.Value;
		ValidateSqlIdentifier(annotations.SchemaName, nameof(SqlServerAuditAnnotationStoreOptions.SchemaName));
		ValidateSqlIdentifier(annotations.TableName, nameof(SqlServerAuditAnnotationStoreOptions.TableName));
		_annotationsTableName = annotations.FullyQualifiedTableName;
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
	private const string CanonicalTenantSql = "COALESCE(TenantId, @UntenantedSentinel)";

	/// <summary>
	/// The application term as this table means it, with a null and an empty application name folded onto
	/// one value.
	/// </summary>
	/// <remarks>
	/// Never compared with <c>=</c>. The column takes the database's collation, which on a stock server
	/// ignores letter case and trailing spaces, while a record is signed and verified under the application
	/// name exactly as supplied. Comparing under the collation appended <c>Orders</c> and <c>orders</c> to
	/// one chain that verification then read as two, and reported a log nobody altered as tampered. Use
	/// <see cref="ChainPartitionSql"/> to group and <see cref="SameApplicationSql"/> to match.
	/// </remarks>
	private const string CanonicalApplicationSql = "COALESCE([ApplicationName], N'')";

	/// <summary>
	/// The grouping key of a chain partition: tenant and application, each by length and bytes, so the
	/// database groups rows exactly as <see cref="AuditChainKey"/> keys them. Binds
	/// <c>@UntenantedSentinel</c>.
	/// </summary>
	private const string ChainPartitionSql =
		$"DATALENGTH({CanonicalTenantSql}), CONVERT(VARBINARY(128), {CanonicalTenantSql}), "
		+ $"DATALENGTH({CanonicalApplicationSql}), CONVERT(VARBINARY(512), {CanonicalApplicationSql})";

	/// <summary>
	/// Matches rows whose application is exactly <c>@ApplicationName</c>, a missing one and an empty one
	/// being the same application.
	/// </summary>
	private const string SameApplicationSql =
		$"DATALENGTH({CanonicalApplicationSql}) = DATALENGTH(COALESCE(@ApplicationName, N'')) "
		+ $"AND CONVERT(VARBINARY(512), {CanonicalApplicationSql}) = CONVERT(VARBINARY(512), COALESCE(@ApplicationName, N''))";

	/// <summary>
	/// Adds the tenant scope to a query being built. This is the <strong>only</strong> place the tenant
	/// predicate is constructed: the NULL-safe form and the ambient resolution are stated once, so a second
	/// read path cannot acquire a subtly different one.
	/// </summary>
	/// <param name="whereClauses">The clause list being built.</param>
	/// <param name="parameters">The parameter set being built.</param>
	/// <param name="tenantTerm">The tenant term to bind, or <see langword="null"/> for the ambient one.</param>
	/// <remarks>
	/// <c>COALESCE</c> is load-bearing, not defensive: a bare <c>TenantId = @TenantId</c> never matches a row
	/// whose tenant column is NULL, so an untenanted caller would read nothing at all rather than reading its
	/// own rows. Every spelling of "no tenant" — a NULL column, and the reserved sentinel the scope binds —
	/// must name the same partition, and this is where those two are reconciled.
	/// </remarks>
	private void AddTenantScope(List<string> whereClauses, DynamicParameters parameters, string? tenantTerm = null)
	{
		whereClauses.Add($"{CanonicalTenantSql} = @TenantId"
			+ $" AND DATALENGTH({CanonicalTenantSql}) = DATALENGTH(@TenantId)"
			+ $" AND CONVERT(VARBINARY(128), {CanonicalTenantSql}) = CONVERT(VARBINARY(128), @TenantId)");
		parameters.Add("@UntenantedSentinel", KeyedTenantPartition.Untenanted.TenantId);
		parameters.Add("@TenantId", tenantTerm ?? ResolveTenantTerm());
	}

	/// <summary>
	/// Resolves the tenant term every read is confined to. Tenancy here is a <em>scope</em> taken from
	/// ambient context, never a filter supplied by the caller: a caller cannot widen the read by omitting a
	/// tenant, nor redirect it by naming another one.
	/// </summary>
	/// <returns>The ambient tenant identifier, or the reserved untenanted sentinel.</returns>
	/// <exception cref="TenantRequiredException">
	/// Multi-tenancy is registered but resolves no tenant — the read fails closed rather than widening to
	/// every tenant's audit events.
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

		await using var connection = new SqlConnection(_options.ConnectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		if (!_options.EnableHashChain)
		{
			var unchainedTag = await ComputeEventTagAsync(auditEvent, null, cancellationToken).ConfigureAwait(false);
			var unchainedSequence = await InsertAuditEventAsync(
				connection, auditEvent, actorIndex, unchainedTag, cancellationToken).ConfigureAwait(false);

			LogStoredAuditEvent(auditEvent.EventId, unchainedSequence);

			return new AuditEventId
			{
				EventId = auditEvent.EventId,
				SequenceNumber = unchainedSequence,
				EventHash = unchainedTag,
				RecordedAt = auditEvent.Timestamp
			};
		}

		// Queues this process's own appends, so they do not race one another into the retry below. It
		// decides nothing about the chain: another application instance holds a different semaphore, and
		// what keeps the chain unforked across instances is the conditional insert in
		// TryAppendToChainAsync.
		await _hashChainLock.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			// The head of the chain partition this record joins, scoped by tenant and application.
			var previousHash = await GetChainHeadTagAsync(auditEvent.ApplicationName, chainTenant, cancellationToken)
				.ConfigureAwait(false);

			while (true)
			{
				var eventHash = await ComputeEventTagAsync(auditEvent, previousHash, cancellationToken).ConfigureAwait(false);

				var attempt = await TryAppendToChainAsync(
					connection, auditEvent, actorIndex, chainTenant, previousHash, eventHash, cancellationToken)
					.ConfigureAwait(false);

				if (attempt.SequenceNumber is { } sequenceNumber)
				{
					LogStoredAuditEvent(auditEvent.EventId, sequenceNumber);

					return new AuditEventId
					{
						EventId = auditEvent.EventId,
						SequenceNumber = sequenceNumber,
						EventHash = eventHash,
						RecordedAt = auditEvent.Timestamp
					};
				}

				// Another instance appended to this chain after its head was read here. Nothing was
				// written; the record is signed again over the head that instance left, and offered again.
				previousHash = attempt.Head;
			}
		}
		finally
		{
			_ = _hashChainLock.Release();
		}
	}

	/// <inheritdoc />
	public async Task<AuditEvent?> GetByIdAsync(string eventId, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrEmpty(eventId);

		await using var connection = new SqlConnection(_options.ConnectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		// A lookup by primary key is still a tenant-scoped read. The identifier alone does not authorise the
		// row: without this predicate a caller holding an event id obtained from anywhere — a log line, an
		// export, a correlation trail — reads another tenant's audit record verbatim. Composed from the same
		// AddTenantScope every other read path uses, so the tenant term has exactly one definition per store.
		var whereClauses = new List<string> { "EventId = @EventId" };
		var parameters = new DynamicParameters();
		parameters.Add("@EventId", eventId);
		AddTenantScope(whereClauses, parameters);

		var sql = $@"
			SELECT EventId, EventType, [Action], Outcome, [Timestamp], ActorId, ActorType,
				   ResourceId, ResourceType, ResourceClassification, TenantId, [ApplicationName], CorrelationId,
				   SessionId, IpAddress, UserAgent, Reason, Metadata, PreviousEventHash, EventHash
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

		await using var connection = new SqlConnection(_options.ConnectionString);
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
			// THE WATERMARK CLOSES THE ENUMERATION SET at this first page, so every later page is bounded
			// by the same ceiling and records appended mid-enumeration are out of scope by construction
			// rather than missed. One extra scalar read, on the first page only. The known gap is stated in
			// ARCHITECTURE.md: sequence allocation is not commit ordering.
			var watermarkSql = $@"
				SELECT COALESCE(MAX(SequenceNumber), 0)
				FROM {_options.FullyQualifiedTableName}
				{(whereClauses.Count > 0 ? "WHERE " + string.Join(" AND ", whereClauses) : "")}";

			watermark = await connection.ExecuteScalarAsync<long>(
				new CommandDefinition(watermarkSql, parameters,
					commandTimeout: _options.CommandTimeoutSeconds,
					cancellationToken: cancellationToken)).ConfigureAwait(false);
		}

		var pageClauses = new List<string>(whereClauses) { "SequenceNumber <= @Watermark" };

		if (hasCursor)
		{
			// EXPANDED rather than a row-value comparison: SQL Server has no (a, b) < (c, d) syntax, so the
			// lexicographic comparison is written out. The cursor must name the same key the sort uses --
			// timestamp first, sequence as tiebreaker -- because a cursor on the sequence alone skips any
			// record whose timestamp sorts later while its sequence is lower, which is the ordinary case for
			// a writer supplying an occurrence instant out of allocation order.
			pageClauses.Add(query.OrderByDescending
				? "([Timestamp] < @CursorTimestamp OR ([Timestamp] = @CursorTimestamp AND SequenceNumber < @CursorSequence))"
				: "([Timestamp] > @CursorTimestamp OR ([Timestamp] = @CursorTimestamp AND SequenceNumber > @CursorSequence))");

			parameters.Add("@CursorTimestamp", new DateTimeOffset(cursorTicks, TimeSpan.Zero));
			parameters.Add("@CursorSequence", cursorSequence);
		}

		var orderBy = query.OrderByDescending
			? "ORDER BY [Timestamp] DESC, SequenceNumber DESC"
			: "ORDER BY [Timestamp] ASC, SequenceNumber ASC";

		// One more row than asked for, so "is there another page" is OBSERVED rather than guessed.
		var sql = $@"
			SELECT TOP (@Limit) EventId, EventType, [Action], Outcome, [Timestamp], ActorId, ActorType,
				   ResourceId, ResourceType, ResourceClassification, TenantId, [ApplicationName], CorrelationId,
				   SessionId, IpAddress, UserAgent, Reason, Metadata, PreviousEventHash, EventHash,
				   SequenceNumber
			FROM {_options.FullyQualifiedTableName}
			WHERE {string.Join(" AND ", pageClauses)}
			{orderBy}";

		parameters.Add("@Watermark", watermark);
		parameters.Add("@Limit", query.MaxResults + 1);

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
	private string StoreIdentity => "sqlserver:" + _options.FullyQualifiedTableName;

	/// <inheritdoc />
	public async Task<long> CountAsync(AuditQuery query, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(query);

		await using var connection = new SqlConnection(_options.ConnectionString);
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
		await using var connection = new SqlConnection(_options.ConnectionString);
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
			SELECT {IntegrityColumnsSql}, SequenceNumber
			FROM {_options.FullyQualifiedTableName}
			WHERE SequenceNumber >= @LowerBound
			  AND SequenceNumber <= @UpperBound
			ORDER BY SequenceNumber ASC";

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
	/// the chain is reported broken — a store that is merely busy accuses its own trail of having records
	/// removed from the end. Two longs read once cannot disagree with themselves.
	/// </remarks>
	private async Task<(long Lower, long Upper)?> ReadRangeBoundsAsync(
		SqlConnection connection,
		DateTimeOffset startDate,
		DateTimeOffset endDate,
		CancellationToken cancellationToken)
	{
		var sql = $@"
			SELECT MIN(SequenceNumber) AS LowerBound, MAX(SequenceNumber) AS UpperBound
			FROM {_options.FullyQualifiedTableName}
			WHERE [Timestamp] >= @StartDate AND [Timestamp] <= @EndDate";

		var bounds = await connection.QuerySingleAsync<RangeBoundsRow>(
				new CommandDefinition(
					sql,
					new { StartDate = startDate, EndDate = endDate },
					commandTimeout: _options.CommandTimeoutSeconds,
					cancellationToken: cancellationToken))
			.ConfigureAwait(false);

		// Both aggregates are NULL over an empty window, and neither is NULL otherwise — MIN and MAX are
		// taken over the same rows — so the pair is present or absent together.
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
		@"EventId, EventType, [Action], Outcome, [Timestamp], ActorId, ActorType,
		  ResourceId, ResourceType, ResourceClassification, TenantId, [ApplicationName], CorrelationId,
		  SessionId, IpAddress, UserAgent, Reason, Metadata, PreviousEventHash, EventHash";

	/// <summary>
	/// Loads, for every chain partition, the tag of the record immediately preceding the verified window.
	/// </summary>
	/// <remarks>
	/// Without these a range slice is indistinguishable from a chain that begins at genesis, so records
	/// deleted from the front of the range would go unreported. A partition with no earlier record is absent
	/// from the result, which is how the caller learns its first in-range record genuinely is the genesis one.
	/// </remarks>
	private async Task<Dictionary<AuditChainKey, string?>> LoadChainAnchorsAsync(
		SqlConnection connection,
		long lowerBound,
		CancellationToken cancellationToken)
	{
		var sql = $@"
			SELECT TenantId, [ApplicationName], EventHash
			FROM (
				SELECT TenantId, [ApplicationName], EventHash,
					   ROW_NUMBER() OVER (
						   PARTITION BY {ChainPartitionSql}
						   ORDER BY SequenceNumber DESC) AS RowNum
				FROM {_options.FullyQualifiedTableName}
				WHERE SequenceNumber < @LowerBound
			) AS Anchors
			WHERE Anchors.RowNum = 1";

		var anchorRows = await connection.QueryAsync<ChainAnchorRow>(
				new CommandDefinition(
					sql,
					new
					{
						LowerBound = lowerBound,
						UntenantedSentinel = KeyedTenantPartition.Untenanted.TenantId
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
		SqlConnection connection,
		long upperBound,
		CancellationToken cancellationToken)
	{
		var sql = $@"
			SELECT {IntegrityColumnsSql}
			FROM (
				SELECT {IntegrityColumnsSql},
					   ROW_NUMBER() OVER (
						   PARTITION BY {ChainPartitionSql}
						   ORDER BY SequenceNumber ASC) AS RowNum
				FROM {_options.FullyQualifiedTableName}
				WHERE SequenceNumber > @UpperBound
			) AS Successors
			WHERE Successors.RowNum = 1";

		var successorRows = await connection.QueryAsync<AuditEventRow>(
				new CommandDefinition(
					sql,
					new
					{
						UpperBound = upperBound,
						UntenantedSentinel = KeyedTenantPartition.Untenanted.TenantId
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
	/// verification, and it is why <see cref="SqlServerAuditOptions.EnableHashChain"/> exists as an explicit
	/// opt-out rather than being silently assumed.
	/// </para>
	/// </remarks>
	private async Task<List<AuditChainPartition>> BuildVerificationPartitionsAsync(
		SqlConnection connection,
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
	public Task<AuditEvent?> GetLastEventAsync(CancellationToken cancellationToken)
	{
		return GetLastEventInternalAsync(applicationName: null, cancellationToken);
	}

	/// <summary>
	/// Stores multiple audit events in a batch.
	/// </summary>
	/// <param name="auditEvents">The audit events to store.</param>
	/// <param name="cancellationToken">A token to cancel the operation.</param>
	/// <returns>The IDs of the stored events.</returns>
	public async Task<IReadOnlyList<AuditEventId>> StoreBatchAsync(
		IEnumerable<AuditEvent> auditEvents,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(auditEvents);

		var results = new List<AuditEventId>();
		foreach (var auditEvent in auditEvents)
		{
			cancellationToken.ThrowIfCancellationRequested();
			var id = await StoreAsync(auditEvent, cancellationToken).ConfigureAwait(false);
			results.Add(id);
		}

		return results;
	}

	/// <inheritdoc />
	public async Task<int> PurgeExpiredAsync(DateTimeOffset cutoff, CancellationToken cancellationToken) =>
		// Estate-wide: no tenant fragment. This is the ONLY way to express an unscoped purge on this store,
		// and it is reachable only by naming this method — never by omitting or widening an argument to the
		// tenant-scoped one. The empty fragment is supplied here, at the site whose name declares the intent.
		await PurgeCoreAsync(cutoff, tenant: null, cancellationToken)
			.ConfigureAwait(false);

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
	/// Deletes the export intents of the events a purge removes, in the purge's transaction: each intent carries a
	/// full copy of its event, so leaving it would keep purged data, and an intent for a purged row would export
	/// a record the store no longer holds.
	/// </summary>
	private string PurgeExportIntentsSql => _exportOutbox is null
		? string.Empty
		: $@"
			DELETE x
			FROM {_exportOutbox.Table} x
			INNER JOIN @ExpiredEvents e ON x.[EventId] = e.[EventId];
";

	/// <summary>
	/// Shared body of both purge members. The tenant fragment is DERIVED from <paramref name="tenant"/>
	/// here rather than passed alongside it. The scope of this DELETE used to be carried by TWO arguments
	/// that had to agree, and disagreement in one direction DESTROYS DATA: a tenant-scoped call whose
	/// fragment was empty silently deleted every tenant's rows. That mistake compiled, and it passed both
	/// the estate-wide arm ("everything older than the cutoff is gone") and the naive tenant arm ("the named
	/// tenant's rows are gone") -- it was visible only to an arm asserting that OTHER tenants SURVIVE. It
	/// was guarded by a runtime consistency check; one argument cannot disagree with itself, so the state is
	/// now unrepresentable and the guard is gone with it.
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
		// NULL-safe by necessity: a bare [TenantId] = @TenantId never matches a row whose tenant column is
		// NULL, so every row written before this table had a tenant column would be unpurgeable -- retained
		// past policy, invisibly. Folding NULL onto the reserved sentinel is how the keyed partition type
		// defines a stored value that cannot name a real tenant.
		var tenantPredicate = tenant is null
			? string.Empty
			: $"\n\t\t\t  AND {CanonicalTenantSql} = @TenantId"
				+ $" AND DATALENGTH({CanonicalTenantSql}) = DATALENGTH(@TenantId)"
				+ $" AND CONVERT(VARBINARY(128), {CanonicalTenantSql}) = CONVERT(VARBINARY(128), @TenantId)";

		var cutoffDate = cutoff;
		await using var connection = new SqlConnection(_options.ConnectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		// An annotation is EXISTENTIALLY DEPENDENT on the event it annotates: its tenant is not stored on
		// the annotation row, it is derived by joining EventId -> AuditEvents.TenantId. Deleting an event
		// and leaving its annotations behind therefore does not merely strand rows — it produces rows whose
		// tenant is NO LONGER DERIVABLE, and every join shape then fails in one of two ways: an INNER JOIN
		// makes them vanish from every tenant (silent, permanent loss), and a LEFT JOIN folded to the
		// untenanted sentinel makes them readable by an untenanted scope (a cross-tenant exposure). Neither
		// is a case worth handling, because the orphan state itself is the invariant violation. So the
		// annotations are deleted WITH their events, in ONE transaction and against the SAME batch, which
		// makes the orphan state unreachable rather than survivable.
		//
		// THE CASCADE IS ENFORCED HERE, IN THIS STATEMENT — NOT BY THE SCHEMA. There is deliberately no
		// FOREIGN KEY and no ON DELETE CASCADE on AuditAnnotations: this package ships no annotation DDL,
		// so a schema-level cascade would hold only for consumers who happened to provision it and would
		// silently not hold for everyone else. Do not delete this join on the assumption that the database
		// is doing it.
		//
		// OUTPUT captures the rows the DELETE ACTUALLY removed, and the annotation delete is keyed to that
		// capture rather than re-evaluating the cutoff predicate. Re-evaluating would race: an event
		// inserted between the two statements could be matched by the second predicate but not the first.
		var sql = $@"
			SET XACT_ABORT ON;
			BEGIN TRANSACTION;

			DECLARE @ExpiredEvents TABLE ([EventId] NVARCHAR(64) NOT NULL PRIMARY KEY);

			-- The tenant fragment is supplied by the calling member, not decided here. An empty fragment is
			-- an estate-wide retention sweep (PurgeExpiredAsync); a non-empty one scopes to a single
			-- partition (PurgeTenantAsync). Neither is reachable by omitting an argument to the other.
			DELETE TOP (@BatchSize) FROM {_options.FullyQualifiedTableName}
			OUTPUT deleted.[EventId] INTO @ExpiredEvents
			WHERE [Timestamp] < @CutoffDate{tenantPredicate};

			-- Annotations are an optional companion feature; a host that never registered the annotation
			-- store has no such table, and retention must not fail for it. Presence is checked rather than
			-- assumed, so this is a no-op there instead of an error.
			IF OBJECT_ID(N'{_annotationsTableName}', N'U') IS NOT NULL
			BEGIN
				DELETE a
				FROM {_annotationsTableName} a
				INNER JOIN @ExpiredEvents e ON a.[EventId] = e.[EventId];
			END
{PurgeExportIntentsSql}

			COMMIT TRANSACTION;

			SELECT COUNT(*) FROM @ExpiredEvents;";

		var totalDeleted = 0;
		int deleted;

		do
		{
			// ExecuteScalar, not Execute: the batch now performs two deletes inside one transaction, so
			// Dapper's rows-affected would report the SUM of events AND annotations. The loop's termination
			// condition compares against CleanupBatchSize, so an inflated count would end the sweep early
			// and leave expired events behind — the statement therefore returns the EVENT count explicitly.
			deleted = await connection.ExecuteScalarAsync<int>(
					new CommandDefinition(
						sql,
						new
						{
							BatchSize = _options.Retention.CleanupBatchSize,
							CutoffDate = cutoffDate,
							// Bound unconditionally. Dapper ignores parameters the statement does not
							// reference, so the estate-wide path simply never uses these — the alternative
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
				LogDeletedExpiredEvents(deleted, cutoffDate);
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

	private async Task<string> ComputeEventTagAsync(AuditEvent auditEvent, string? previousHash, CancellationToken cancellationToken) =>
		await _integrity.ComputeTagAsync(
			AuditEventCanonicalizer.Canonicalize(auditEvent), previousHash, cancellationToken).ConfigureAwait(false);

	/// <summary>
	/// Computes the (key id, index) pairs a query's actor filter is matched against, under the tenant the read is
	/// scoped to: one pair for every signing key the stored rows were indexed under.
	/// </summary>
	private async ValueTask<IReadOnlyList<(string KeyId, byte[] Hash)>?> ComputeQueryActorTermsAsync(
		SqlConnection connection, AuditQuery query, CancellationToken cancellationToken)
	{
		if (string.IsNullOrEmpty(query.ActorId))
		{
			return null;
		}

		// Every key any row was indexed under, across tenants: key ids are not tenant data, and a key that only
		// another tenant's rows name costs one extra hash term, never a wrong answer.
		var keyIds = (await connection.QueryAsync<string>(
				new CommandDefinition(
					$"SELECT DISTINCT ActorIdHashKeyId FROM {_options.FullyQualifiedTableName} WHERE ActorIdHashKeyId IS NOT NULL",
					commandTimeout: _options.CommandTimeoutSeconds,
					cancellationToken: cancellationToken))
			.ConfigureAwait(false)).ToArray();

		return await _actorIndex.ComputeLookupTermsAsync(keyIds, ResolveTenantTerm(), query.ActorId, cancellationToken)
			.ConfigureAwait(false);
	}

	/// <inheritdoc />
	async Task<bool> IAuditActorIndexedStore.HasUnindexedActorsAsync(CancellationToken cancellationToken)
	{
		var whereClauses = new List<string> { "ActorIdHashKeyId IS NULL", "ActorIdHash IS NULL" };
		var parameters = new DynamicParameters();
		AddTenantScope(whereClauses, parameters);

		await using var connection = new SqlConnection(_options.ConnectionString);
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
		await using var connection = new SqlConnection(_options.ConnectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
		var rows = await connection.QueryAsync<AuditEventRow>(
				new CommandDefinition(
					$"SELECT TOP (@Max) {IntegrityColumnsSql} FROM {_options.FullyQualifiedTableName} "
					+ "WHERE ActorIdHashKeyId IS NULL AND ActorIdHash IS NULL ORDER BY SequenceNumber",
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
		parameters.Add("@EventId", auditEvent.EventId);
		parameters.Add("@ActorIdHash", hash, System.Data.DbType.Binary, size: 32);
		parameters.Add("@ActorIdHashKeyId", keyId);

		await using var connection = new SqlConnection(_options.ConnectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
		return await connection.ExecuteAsync(
				new CommandDefinition(
					$"UPDATE {_options.FullyQualifiedTableName} SET ActorIdHash = @ActorIdHash, ActorIdHashKeyId = @ActorIdHashKeyId "
					+ "WHERE EventId = @EventId AND ActorIdHash IS NULL",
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
			whereClauses.Add("[Timestamp] >= @StartDate");
			parameters.Add("@StartDate", query.StartDate.Value);
		}

		if (query.EndDate.HasValue)
		{
			whereClauses.Add("[Timestamp] <= @EndDate");
			parameters.Add("@EndDate", query.EndDate.Value);
		}

		if (query.EventTypes is { Count: > 0 })
		{
			whereClauses.Add("EventType IN @EventTypes");
			parameters.Add("@EventTypes", query.EventTypes.Select(e => (int)e).ToArray());
		}

		if (query.Outcomes is { Count: > 0 })
		{
			whereClauses.Add("Outcome IN @Outcomes");
			parameters.Add("@Outcomes", query.Outcomes.Select(o => (int)o).ToArray());
		}

		if (actorTerms is not null)
		{
			// Through the index, which is what makes an encrypted actor findable: one (key, hash) pair per signing
			// key the rows were indexed under, so a rotation does not hide the rows indexed before it. A row written
			// before the index existed carries neither and a plaintext actor id, so it is matched on that instead.
			var terms = new List<string>(actorTerms.Count + 1);
			for (var i = 0; i < actorTerms.Count; i++)
			{
				terms.Add($"(ActorIdHashKeyId = @ActorIdHashKeyId{i} AND ActorIdHash = @ActorIdHash{i})");
				parameters.Add($"@ActorIdHashKeyId{i}", actorTerms[i].KeyId);
				parameters.Add($"@ActorIdHash{i}", actorTerms[i].Hash, System.Data.DbType.Binary, size: 32);
			}

			terms.Add("(ActorIdHashKeyId IS NULL AND ActorIdHash IS NULL AND ActorId = @ActorId)");
			whereClauses.Add("(" + string.Join(" OR ", terms) + ")");
			parameters.Add("@ActorId", query.ActorId);
		}

		if (!string.IsNullOrEmpty(query.ResourceId))
		{
			whereClauses.Add("ResourceId = @ResourceId");
			parameters.Add("@ResourceId", query.ResourceId);
		}

		if (!string.IsNullOrEmpty(query.ResourceType))
		{
			whereClauses.Add("ResourceType = @ResourceType");
			parameters.Add("@ResourceType", query.ResourceType);
		}

		if (query.MinimumClassification.HasValue)
		{
			whereClauses.Add("ResourceClassification >= @MinClassification");
			parameters.Add("@MinClassification", (int)query.MinimumClassification.Value);
		}

		// SECURITY: the tenant term is a SCOPE, not a filter, and is therefore added UNCONDITIONALLY from
		// ambient context. It previously sat in this list between MinimumClassification and ApplicationName
		// — one optional predicate among many — so omitting query.TenantId returned every tenant's audit
		// events, and naming another tenant returned theirs. query.TenantId is deliberately not consulted.
		AddTenantScope(whereClauses, parameters);

		if (!string.IsNullOrEmpty(query.ApplicationName))
		{
			whereClauses.Add("[ApplicationName] = @ApplicationName");
			parameters.Add("@ApplicationName", query.ApplicationName);
		}

		if (!string.IsNullOrEmpty(query.CorrelationId))
		{
			whereClauses.Add("CorrelationId = @CorrelationId");
			parameters.Add("@CorrelationId", query.CorrelationId);
		}

		if (!string.IsNullOrEmpty(query.Action))
		{
			whereClauses.Add("[Action] = @Action");
			parameters.Add("@Action", query.Action);
		}

		if (!string.IsNullOrEmpty(query.IpAddress))
		{
			whereClauses.Add("IpAddress = @IpAddress");
			parameters.Add("@IpAddress", query.IpAddress);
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
					SqlServerAuditJsonContext.Default.DictionaryStringString),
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

	/// <summary>
	/// Appends a record to its chain if, and only if, the chain's head is still the record it was signed to
	/// follow.
	/// </summary>
	/// <returns>
	/// The stored record's sequence number; or no sequence number and the chain's present head tag, when
	/// another writer extended the chain first and nothing was written.
	/// </returns>
	/// <remarks>
	/// <para>
	/// One statement batch, one transaction: take the partition's lock, read the head again, insert only if
	/// it is the head named, commit. The lock is what makes the read and the insert one step as seen by
	/// every other writer of this chain, in this process or another, and it is held for the duration of
	/// this batch on the server and never across a round trip. A record is therefore committed only while
	/// naming the record that precedes it, which is the invariant verification reads: within a partition
	/// the committed rows, in sequence order, are always an unbroken run of the chain.
	/// </para>
	/// <para>
	/// The isolation level is stated because the property depends on it: the head must be read after the
	/// lock is granted, as of that moment. Under a level that fixes the transaction's view at its first
	/// statement the read would see the table as it was before the wait, and name a head another writer
	/// had already built on.
	/// </para>
	/// <para>
	/// The lock is named by the table's identity as the database resolves it, so two hosts configured with
	/// two spellings of one table still take one lock.
	/// </para>
	/// </remarks>
	private async Task<ChainAppendAttempt> TryAppendToChainAsync(
		SqlConnection connection,
		AuditEvent auditEvent,
		(string KeyId, byte[] Hash) actorIndex,
		string chainTenant,
		string? previousHash,
		string eventHash,
		CancellationToken cancellationToken)
	{
		var parameters = BuildInsertParameters(auditEvent, actorIndex, previousHash, eventHash);
		var partition = new List<string>();
		AddTenantScope(partition, parameters, chainTenant);
		partition.Add(SameApplicationSql);
		parameters.Add("@ChainTable", _options.FullyQualifiedTableName);
		parameters.Add("@ChainPartition", AuditChainLock.Name(chainTenant, auditEvent.ApplicationName));
		parameters.Add("@ChainLockTimeoutMs", _options.CommandTimeoutSeconds > 0 ? _options.CommandTimeoutSeconds * 1000 : -1);

		var enqueue = _exportOutbox is null
			? string.Empty
			: _exportOutbox.BuildEnqueue(
				auditEvent with { PreviousEventHash = previousHash, EventHash = eventHash }, parameters);

		var sql = $@"
			SET XACT_ABORT ON;
			SET TRANSACTION ISOLATION LEVEL READ COMMITTED;

			DECLARE @Stored TABLE ([SequenceNumber] BIGINT NOT NULL);
			DECLARE @ChainLock NVARCHAR(255) = CONCAT(N'excalibur-audit-chain:', OBJECT_ID(@ChainTable), N':', @ChainPartition);
			DECLARE @ChainLockResult INT;
			DECLARE @ChainHead NVARCHAR(512);

			BEGIN TRANSACTION;

			EXEC @ChainLockResult = sp_getapplock
				@Resource = @ChainLock, @LockMode = N'Exclusive', @LockOwner = N'Transaction', @LockTimeout = @ChainLockTimeoutMs;

			IF @ChainLockResult < 0
			BEGIN
				ROLLBACK TRANSACTION;
				THROW 51000, N'The audit record was not stored: its turn on the audit chain did not come within the command timeout.', 1;
			END;

			SET @ChainHead = (
				SELECT TOP 1 EventHash
				FROM {_options.FullyQualifiedTableName}
				WHERE {string.Join(" AND ", partition)}
				ORDER BY SequenceNumber DESC);

			IF (@ChainHead IS NULL AND @PreviousEventHash IS NULL)
				OR (@ChainHead = @PreviousEventHash COLLATE Latin1_General_BIN2)
			BEGIN
				{InsertSql("OUTPUT INSERTED.SequenceNumber INTO @Stored")};
				{enqueue}
			END;

			COMMIT TRANSACTION;

			SELECT (SELECT [SequenceNumber] FROM @Stored) AS SequenceNumber, @ChainHead AS Head;";

		try
		{
			return await connection.QuerySingleAsync<ChainAppendAttempt>(
					new CommandDefinition(sql, parameters, commandTimeout: _options.CommandTimeoutSeconds,
						cancellationToken: cancellationToken))
				.ConfigureAwait(false);
		}
		catch (SqlException ex) when (IsDuplicateKeyViolation(ex))
		{
			// See InsertAuditEventAsync: only a duplicate event id is translated.
			throw new InvalidOperationException(
				$"An audit event with id '{auditEvent.EventId}' already exists.", ex);
		}
	}

	/// <summary>The outcome of one conditional append: a sequence number, or the head that was there instead.</summary>
	private sealed class ChainAppendAttempt
	{
		public long? SequenceNumber { get; set; }

		public string? Head { get; set; }
	}

	private string InsertSql(string outputClause) => $@"
				INSERT INTO {_options.FullyQualifiedTableName}
				(EventId, EventType, [Action], Outcome, [Timestamp], ActorId, ActorIdHash, ActorIdHashKeyId, ActorType,
				 ResourceId, ResourceType, ResourceClassification, TenantId, [ApplicationName], CorrelationId,
				 SessionId, IpAddress, UserAgent, Reason, Metadata, PreviousEventHash, EventHash)
				{outputClause}
				VALUES
				(@EventId, @EventType, @Action, @Outcome, @Timestamp, @ActorId, @ActorIdHash, @ActorIdHashKeyId, @ActorType,
				 @ResourceId, @ResourceType, @ResourceClassification, @TenantId, @ApplicationName, @CorrelationId,
				 @SessionId, @IpAddress, @UserAgent, @Reason, @Metadata, @PreviousEventHash, @EventHash)";

	private static DynamicParameters BuildInsertParameters(
		AuditEvent auditEvent,
		(string KeyId, byte[] Hash) actorIndex,
		string? previousHash,
		string eventHash)
	{
		var parameters = new DynamicParameters();
		parameters.Add("@EventId", auditEvent.EventId);
		parameters.Add("@EventType", (int)auditEvent.EventType);
		parameters.Add("@Action", auditEvent.Action);
		parameters.Add("@Outcome", (int)auditEvent.Outcome);
		parameters.Add("@Timestamp", auditEvent.Timestamp);
		parameters.Add("@ActorId", auditEvent.ActorId);
		parameters.Add("@ActorIdHash", actorIndex.Hash, System.Data.DbType.Binary, size: 32);
		parameters.Add("@ActorIdHashKeyId", actorIndex.KeyId);
		parameters.Add("@ActorType", auditEvent.ActorType);
		parameters.Add("@ResourceId", auditEvent.ResourceId);
		parameters.Add("@ResourceType", auditEvent.ResourceType);
		parameters.Add("@ResourceClassification",
			auditEvent.ResourceClassification.HasValue ? (int)auditEvent.ResourceClassification.Value : null);
		// The column is NOT NULL and untenanted rows carry the reserved sentinel, so the raw nullable cannot
		// be bound directly: an event captured with no ambient tenant has a null TenantId by design (the
		// context middleware documents that), and binding it would throw on every untenanted audit write.
		//
		// FromStoredValue rather than `?? sentinel` because it is total over every value that cannot name a
		// real tenant: null, empty AND whitespace all map to the sentinel. A bare null-coalesce would let
		// whitespace through and persist a row that no tenant-scoped predicate can ever match — unreachable
		// audit data, which is the failure this column's NOT NULL exists to prevent.
		parameters.Add("@TenantId", KeyedTenantPartition.FromStoredValue(auditEvent.TenantId).TenantId);
		parameters.Add("@ApplicationName", auditEvent.ApplicationName);
		parameters.Add("@CorrelationId", auditEvent.CorrelationId);
		parameters.Add("@SessionId", auditEvent.SessionId);
		parameters.Add("@IpAddress", auditEvent.IpAddress);
		parameters.Add("@UserAgent", auditEvent.UserAgent);
		parameters.Add("@Reason", auditEvent.Reason);
		parameters.Add("@Metadata", auditEvent.Metadata is not null
			? JsonSerializer.Serialize(
				auditEvent.Metadata,
				SqlServerAuditJsonContext.Default.IReadOnlyDictionaryStringString)
			: null);
		// An NVARCHAR(512) rather than Dapper's default width, so the comparison against the chain head is
		// between two values of the column's own type.
		parameters.Add("@PreviousEventHash", previousHash, System.Data.DbType.String, size: 512);
		parameters.Add("@EventHash", eventHash);
		return parameters;
	}

	/// <summary>Inserts a record that belongs to no chain: hash chaining is switched off.</summary>
	private async Task<long> InsertAuditEventAsync(
		SqlConnection connection,
		AuditEvent auditEvent,
		(string KeyId, byte[] Hash) actorIndex,
		string eventHash,
		CancellationToken cancellationToken)
	{
		var parameters = BuildInsertParameters(auditEvent, actorIndex, previousHash: null, eventHash);
		var sql = InsertSql("OUTPUT INSERTED.SequenceNumber");

		try
		{
			if (_exportOutbox is null || _exportOutbox.ExporterNames.Count == 0)
			{
				return await connection.ExecuteScalarAsync<long>(
						new CommandDefinition(sql, parameters, commandTimeout: _options.CommandTimeoutSeconds,
							cancellationToken: cancellationToken))
					.ConfigureAwait(false);
			}

			// The row and its export intents are one transaction: an intent never exists for a row that was not
			// stored, and a stored row is never left without its intents.
			var enqueue = _exportOutbox.BuildEnqueue(auditEvent with { PreviousEventHash = null, EventHash = eventHash }, parameters);
			await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken)
				.ConfigureAwait(false);
			var sequenceNumber = await connection.ExecuteScalarAsync<long>(
					new CommandDefinition(sql, parameters, transaction, _options.CommandTimeoutSeconds,
						cancellationToken: cancellationToken))
				.ConfigureAwait(false);
			_ = await connection.ExecuteAsync(
					new CommandDefinition(enqueue, parameters, transaction, _options.CommandTimeoutSeconds,
						cancellationToken: cancellationToken))
				.ConfigureAwait(false);
			await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
			return sequenceNumber;
		}
		catch (SqlException ex) when (IsDuplicateKeyViolation(ex))
		{
			// This method inserts; it does not upsert. A caller that re-stores an existing event id — the
			// shape a retried publisher produces — is making a mistake the shipped conformance contract
			// already names (StoreAsync_DuplicateId_ShouldThrowInvalidOperationException). The raw provider
			// type is the wrong way to tell them: it forces every consumer to reference the SQL Server client
			// and know its error numbers just to catch a condition the abstraction already defines, and it is
			// a driver type the framework otherwise keeps behind IDataRequest. The filter is narrow on
			// purpose — only a duplicate-key violation is translated, so a connection failure, a timeout, or a
			// constraint we did not anticipate still surfaces unchanged rather than being reported as a
			// duplicate.
			throw new InvalidOperationException(
				$"An audit event with id '{auditEvent.EventId}' already exists.", ex);
		}
	}

	/// <summary>
	/// Indicates whether a SQL Server error is a primary-key or unique-index violation (2627 / 2601).
	/// </summary>
	/// <remarks>
	/// Used as an exception filter so only this one condition is translated. A broad catch would report
	/// an unrelated failure — a dropped connection, a timeout, a check constraint — as a duplicate, which
	/// is worse than not translating at all: the caller would be told the row exists when it does not.
	/// </remarks>
	private static bool IsDuplicateKeyViolation(SqlException ex)
		=> ex.Number is 2627 or 2601;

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
		await using var connection = new SqlConnection(_options.ConnectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		var whereClauses = new List<string>();
		var parameters = new DynamicParameters();

		AddTenantScope(whereClauses, parameters, chainTenant);

		whereClauses.Add(SameApplicationSql);
		parameters.Add("@ApplicationName", applicationName);

		var sql = $@"
			SELECT TOP 1 EventHash
			FROM {_options.FullyQualifiedTableName}
			WHERE {string.Join(" AND ", whereClauses)}
			ORDER BY SequenceNumber DESC";

		return await connection.ExecuteScalarAsync<string?>(
				new CommandDefinition(sql, parameters, commandTimeout: _options.CommandTimeoutSeconds,
					cancellationToken: cancellationToken))
			.ConfigureAwait(false);
	}

	private async Task<AuditEvent?> GetLastEventInternalAsync(
		string? applicationName,
		CancellationToken cancellationToken)
	{
		await using var connection = new SqlConnection(_options.ConnectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		var whereClauses = new List<string>();
		var parameters = new DynamicParameters();

		// SECURITY: scope, not filter — bound unconditionally from ambient context. The interface no
		// longer accepts a caller-supplied tenant id at all (it was never consulted here even when it did:
		// passing null previously widened this read to every tenant, and passing another tenant's id
		// redirected it to theirs), so the scoping belief the parameter invited is now unformable.
		AddTenantScope(whereClauses, parameters);

		if (!string.IsNullOrEmpty(applicationName))
		{
			whereClauses.Add("[ApplicationName] = @ApplicationName");
			parameters.Add("@ApplicationName", applicationName);
		}

		var whereClause = whereClauses.Count > 0
			? "WHERE " + string.Join(" AND ", whereClauses)
			: "";

		var sql = $@"
			SELECT TOP 1 EventId, EventType, [Action], Outcome, [Timestamp], ActorId, ActorType,
				   ResourceId, ResourceType, ResourceClassification, TenantId, [ApplicationName], CorrelationId,
				   SessionId, IpAddress, UserAgent, Reason, Metadata, PreviousEventHash, EventHash
			FROM {_options.FullyQualifiedTableName}
			{whereClause}
			ORDER BY SequenceNumber DESC";

		var row = await connection.QuerySingleOrDefaultAsync<AuditEventRow>(
				new CommandDefinition(sql, parameters, commandTimeout: _options.CommandTimeoutSeconds,
					cancellationToken: cancellationToken))
			.ConfigureAwait(false);

		return row is null ? null : MapToAuditEvent(row);
	}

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
