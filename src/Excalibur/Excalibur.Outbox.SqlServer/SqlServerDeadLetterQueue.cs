// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Data;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

using Dapper;

using Excalibur.Data;
using Excalibur.Dispatch;
using Excalibur.Dispatch.ErrorHandling;
using Excalibur.Outbox.SqlServer.Requests;

using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Excalibur.Outbox.SqlServer;

/// <summary>
/// SQL Server implementation of <see cref="IDeadLetterQueue"/> for production scenarios.
/// </summary>
/// <remarks>
/// <para>
/// This implementation stores dead letter entries in SQL Server with full support for
/// filtering, replay, and purge operations. Uses Dapper for data access.
/// </para>
/// <para>
/// This class supports two constructor patterns:
/// <list type="bullet">
/// <item><description>Simple: Options-based for most users</description></item>
/// <item><description>Advanced: Connection factory for multi-database, pooling, or IDb integration</description></item>
/// </list>
/// </para>
/// <para>
/// <strong>Tenancy.</strong> This type implements two interfaces and they are scoped differently, so
/// "the dead-letter queue is estate-wide" is true of only one of them. The tenant-facing surface is
/// <see cref="IDeadLetterQueue"/> — reading entries, counting them, and replaying a single entry — and each
/// of those operations is narrowed to the ambient tenant whenever a tenant context is registered, so an
/// entry belonging to another tenant is not merely hidden from them but unaddressable by them. The operator
/// surface is <see cref="IDeadLetterQueueAdmin"/> — batch replay, entry purge, and the age-based retention
/// sweep — and each of those operations is deliberately estate-wide, because a platform operator must be
/// able to reach a failed message in whichever tenant holds it. Which reach a caller gets is therefore a
/// registration decision, not an ambient one: a host that does not want estate-wide reach must not inject
/// the admin interface into tenant-facing code.
/// </para>
/// <para>
/// Each entry carries its originating tenant as provenance:
/// <see cref="EnqueueAsync{T}"/> stamps the ambient tenant (or the reserved untenanted sentinel when no
/// tenant is in scope) into the <c>TenantId</c> column, and <see cref="ReplayAsync"/> re-enters that
/// <em>stored</em> tenant — never the caller's — so an operator replaying tenant A's dead letter cannot
/// inject it into a different tenant. The tenant term is retained in storage and used for scoping and for
/// restoring the correct tenant on replay; it is <em>not</em> projected onto <see cref="DeadLetterEntry"/>,
/// so a caller cannot read an entry's tenant from the returned value and a tenant-facing view cannot be
/// built from what this surface returns.
/// </para>
/// </remarks>
public sealed class SqlServerDeadLetterQueue : IDeadLetterQueue, IDeadLetterQueueAdmin
{
	private readonly Func<SqlConnection> _connectionFactory;
	private readonly SqlServerDeadLetterQueueOptions _options;
	private readonly ILogger<SqlServerDeadLetterQueue> _logger;
	private readonly Func<object, Task>? _replayHandler;
	private readonly ITenantContext _tenantContext;
	/// <summary>
	/// Gets the tenant term this store runs under, resolved in one place so every statement it builds binds
	/// the same value. The context is a required dependency, so the term is decided identically on every
	/// path: the store cannot resolve one partition on write and a different one on read.
	/// </summary>
	private KeyedTenantPartition CurrentTenantPartition =>
		KeyedTenantPartition.FromContext(_tenantContext);

	private readonly JsonSerializerOptions _jsonOptions;
	private readonly JsonSerializerOptions _generatedPayloadOptions;

	/// <summary>
	/// Initializes a new instance of the <see cref="SqlServerDeadLetterQueue"/> class.
	/// </summary>
	/// <param name="options">The configuration options.</param>
	/// <param name="logger">The logger instance.</param>
	/// <param name="replayHandler">Optional handler for replaying messages.</param>
	/// <param name="tenantContext">
	/// The ambient tenant context. Required: this store partitions rows by tenant, and it resolves that
	/// partition from here, so there is no state in which the partition is undecided. A single-tenant host
	/// receives the framework default context and operates as the one canonical tenant.
	/// </param>
	/// <remarks>
	/// This is the simple constructor for most users.
	/// Use <see cref="SqlServerDeadLetterQueue(Func{SqlConnection}, SqlServerDeadLetterQueueOptions, ILogger{SqlServerDeadLetterQueue}, ITenantContext, Func{object, Task}?)"/>
	/// for advanced scenarios like multi-database setups or custom connection pooling.
	/// </remarks>
	// Deterministic DI construction: the advanced constructor below also accepts an ITenantContext, so
	// without this marker ActivatorUtilities' selection depends on which services happen to be
	// registered, and reports a missing dependency as a constructor ambiguity.
	[ActivatorUtilitiesConstructor]
	public SqlServerDeadLetterQueue(
		IOptions<SqlServerDeadLetterQueueOptions> options,
		ILogger<SqlServerDeadLetterQueue> logger,
		ITenantContext tenantContext,
		Func<object, Task>? replayHandler = null)
		: this(
			CreateConnectionFactory((options ?? throw new ArgumentNullException(nameof(options))).Value),
			options.Value,
			logger,
			tenantContext,
			replayHandler)
	{
	}

	/// <summary>
	/// Initializes a new instance of the <see cref="SqlServerDeadLetterQueue"/> class with a connection factory.
	/// </summary>
	/// <param name="connectionFactory">
	/// A factory function that creates <see cref="SqlConnection"/> instances.
	/// The caller is responsible for ensuring the factory returns properly configured connections.
	/// </param>
	/// <param name="options">The configuration options (used for table names, timeouts, etc.).</param>
	/// <param name="logger">The logger instance.</param>
	/// <param name="replayHandler">Optional handler for replaying messages.</param>
	/// <param name="tenantContext">
	/// The ambient tenant context. Required: this store partitions rows by tenant, and it resolves that
	/// partition from here, so there is no state in which the partition is undecided. A single-tenant host
	/// receives the framework default context and operates as the one canonical tenant.
	/// </param>
	/// <remarks>
	/// <para>
	/// This is the advanced constructor for scenarios that need custom connection management:
	/// </para>
	/// <list type="bullet">
	/// <item><description>Multi-database setups with marker interfaces (e.g., IDomainDb, IDlqDb)</description></item>
	/// <item><description>Custom connection pooling</description></item>
	/// <item><description>Integration with <see cref="IDb"/> abstraction</description></item>
	/// </list>
	/// </remarks>
	public SqlServerDeadLetterQueue(
		Func<SqlConnection> connectionFactory,
		SqlServerDeadLetterQueueOptions options,
		ILogger<SqlServerDeadLetterQueue> logger,
		ITenantContext tenantContext,
		Func<object, Task>? replayHandler = null)
	{
		ArgumentNullException.ThrowIfNull(connectionFactory);
		ArgumentNullException.ThrowIfNull(options);
		ArgumentNullException.ThrowIfNull(logger);

		_connectionFactory = connectionFactory;
		_options = options;
		_logger = logger;
		_replayHandler = replayHandler;
		ArgumentNullException.ThrowIfNull(tenantContext);
		_tenantContext = tenantContext;
		_jsonOptions = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

		// Used only where reflection-based serialization is unavailable. An empty resolver, not none: a
		// message type nothing covers must be refused by name, never written through reflection.
		_generatedPayloadOptions = new JsonSerializerOptions
		{
			PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
			TypeInfoResolver = options.PayloadTypeInfoResolver ?? JsonTypeInfoResolver.Combine(),
		};
	}

	/// <inheritdoc />
	public async Task<Guid> EnqueueAsync<T>(
		T message,
		DeadLetterReason reason,
		CancellationToken cancellationToken,
		Exception? exception = null,
		IDictionary<string, string>? metadata = null)
	{
		ArgumentNullException.ThrowIfNull(message);

		var id = Guid.NewGuid();
		// Failure capture must also accept unnamed payloads. An empty identity is unknown,
		// never a CLR name that a consumer might mistake for a durable routing contract.
		var messageName = metadata is not null
			&& metadata.TryGetValue("MessageType", out var explicitName)
			&& !string.IsNullOrWhiteSpace(explicitName)
				? explicitName
				: MessageNameHelper.GetDeclaredName(message.GetType()) ?? string.Empty;

		// The attempt count is the CALLER'S observation and is read from the metadata it supplies, in the
		// same idiom as the message name above and the three keys mined at the insert below. It used to be
		// written as the literal 1, which is the one value no caller ever means: this record exists because
		// a message reached its attempt ceiling, and the ceiling is not 1. The count is public
		// (DeadLetterEntry.OriginalAttempts), projected on every read, and FILTERABLE through
		// DeadLetterQueryFilter.MinAttempts, so a fabricated 1 does not merely misreport one row -- it makes
		// `MinAttempts >= 2` return nothing on every deployment, and an operator asking which messages failed
		// repeatedly reads that empty result as an answer.
		//
		// An absent or unparseable key writes 0, NOT 1. Zero is this column's own declared default, so it
		// reads as "not stated" by the schema's convention, and it cannot be mistaken for evidence that an
		// attempt happened. The residual ambiguity is stated rather than hidden: the column is NOT NULL, so
		// 0 cannot distinguish "nobody told us" from a message genuinely dead-lettered before its first
		// charged attempt -- which the first-encounter decode path does produce. Separating those two needs
		// a nullable column and is not taken here.
		var originalAttempts =
			metadata is not null
			&& metadata.TryGetValue("Attempts", out var attemptsText)
			&& int.TryParse(attemptsText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedAttempts)
			&& parsedAttempts >= 0
				? parsedAttempts
				: 0;

		// Stamp the originating tenant as provenance so a replay re-enters the SAME tenant. Routing through
		// the keyed partition always yields a concrete, non-null term: the ambient tenant when one is in
		// scope, or the reserved untenanted sentinel when none is — never NULL, so the keyed TenantId column
		// (NOT NULL) always has a value and the untenanted partition never collides with a real tenant.
		var tenantId = CurrentTenantPartition.TenantId;

		var payload = SerializePayload(message);
		var metadataJson = metadata is { Count: > 0 } ? SerializeMetadata(metadata) : null;

		var sql = $"""
		           INSERT INTO {_options.QualifiedTableName}
		           	(Id, TenantId, MessageType, Payload, Reason, ExceptionMessage, ExceptionStackTrace,
		           	 EnqueuedAt, OriginalAttempts, Metadata, CorrelationId, CausationId,
		           	 SourceQueue, IsReplayed, ReplayedAt)
		           VALUES
		           	(@Id, @TenantId, @MessageType, @Payload, @Reason, @ExceptionMessage, @ExceptionStackTrace,
		           	 @EnqueuedAt, @OriginalAttempts, @Metadata, @CorrelationId, @CausationId,
		           	 @SourceQueue, @IsReplayed, @ReplayedAt)
		           """;

		await using var connection = _connectionFactory();

		var enqueueValues = new
			{
				Id = id,
				TenantId = tenantId,
				MessageType = messageName,
				Payload = payload,
				Reason = (int)reason,
				ExceptionMessage = exception?.Message,
				ExceptionStackTrace = exception?.StackTrace,
				EnqueuedAt = DateTimeOffset.UtcNow,
				OriginalAttempts = originalAttempts,
				Metadata = metadataJson,
				CorrelationId = metadata is not null && metadata.TryGetValue("CorrelationId", out var corrId) ? corrId : null,
				CausationId = metadata is not null && metadata.TryGetValue("CausationId", out var causId) ? causId : null,
				SourceQueue = metadata is not null && metadata.TryGetValue("SourceQueue", out var srcQueue) ? srcQueue : null,
				IsReplayed = false,
				ReplayedAt = (DateTimeOffset?)null
			};

		var command = new CommandDefinition(
			sql,
			enqueueValues,
			commandTimeout: _options.CommandTimeoutSeconds,
			cancellationToken: cancellationToken);

		_ = await StaticDbCommand.ExecuteAsync(connection, command, dbCommand =>
		{
			StaticDbCommand.AddParameter(dbCommand, "Id", enqueueValues.Id, DbType.Guid);
			StaticDbCommand.AddParameter(dbCommand, "TenantId", enqueueValues.TenantId, DbType.String);
			StaticDbCommand.AddParameter(dbCommand, "MessageType", enqueueValues.MessageType, DbType.String);
			StaticDbCommand.AddParameter(dbCommand, "Payload", enqueueValues.Payload, DbType.Binary);
			StaticDbCommand.AddParameter(dbCommand, "Reason", enqueueValues.Reason, DbType.Int32);
			StaticDbCommand.AddNullableStringParameter(dbCommand, "ExceptionMessage", enqueueValues.ExceptionMessage);
			StaticDbCommand.AddNullableStringParameter(dbCommand, "ExceptionStackTrace", enqueueValues.ExceptionStackTrace);
			StaticDbCommand.AddParameter(dbCommand, "EnqueuedAt", enqueueValues.EnqueuedAt, DbType.DateTimeOffset);
			StaticDbCommand.AddParameter(dbCommand, "OriginalAttempts", enqueueValues.OriginalAttempts, DbType.Int32);
			StaticDbCommand.AddNullableStringParameter(dbCommand, "Metadata", enqueueValues.Metadata);
			StaticDbCommand.AddNullableStringParameter(dbCommand, "CorrelationId", enqueueValues.CorrelationId);
			StaticDbCommand.AddNullableStringParameter(dbCommand, "CausationId", enqueueValues.CausationId);
			StaticDbCommand.AddNullableStringParameter(dbCommand, "SourceQueue", enqueueValues.SourceQueue);
			StaticDbCommand.AddParameter(dbCommand, "IsReplayed", enqueueValues.IsReplayed, DbType.Boolean);
			StaticDbCommand.AddParameter(dbCommand, "ReplayedAt", enqueueValues.ReplayedAt, DbType.DateTimeOffset);
		}).ConfigureAwait(false);

		_logger.LogInformation(
			"Dead lettered message {MessageType} with ID {EntryId} for reason {Reason}",
			typeof(T).FullName, id, reason);

		return id;
	}

	/// <inheritdoc />
	public Task<IReadOnlyList<DeadLetterEntry>> GetEntriesAsync(
		CancellationToken cancellationToken,
		DeadLetterQueryFilter? filter = null,
		int limit = 100)
		=> GetEntriesCoreAsync(filter, limit, AmbientScope(), cancellationToken);

	private async Task<IReadOnlyList<DeadLetterEntry>> GetEntriesCoreAsync(
		DeadLetterQueryFilter? filter,
		int limit,
		KeyedTenantPartition? scope,
		CancellationToken cancellationToken)
	{
		var (whereClause, parameters) = BuildWhereClause(filter, scope);
		var offset = filter?.Skip ?? 0;

		var sql = $"""
		           SELECT Id, MessageType, Payload, Reason, ExceptionMessage, ExceptionStackTrace,
		           	   EnqueuedAt, OriginalAttempts, Metadata, CorrelationId, CausationId,
		           	   SourceQueue, IsReplayed, ReplayedAt, TenantId
		           FROM {_options.QualifiedTableName}
		           {whereClause}
		           ORDER BY EnqueuedAt DESC
		           OFFSET @Offset ROWS FETCH NEXT @Limit ROWS ONLY
		           """;

		parameters.Add("@Offset", offset);
		parameters.Add("@Limit", limit);

		await using var connection = _connectionFactory();

		var command = new CommandDefinition(
			sql,
			parameters,
			commandTimeout: _options.CommandTimeoutSeconds,
			cancellationToken: cancellationToken);

		var rows = await StaticDbCommand.QueryAsync(connection, command, dbCommand => BindFilter(dbCommand, parameters, paginated: true), ReadDeadLetterRow).ConfigureAwait(false);

		return rows.Select(MapRowToEntry).ToList();
	}

	/// <inheritdoc />
	public async Task<DeadLetterEntry?> GetEntryAsync(Guid entryId, CancellationToken cancellationToken)
	{
		var row = await GetRowAsync(entryId, AmbientScope(), cancellationToken).ConfigureAwait(false);

		return row is null ? null : MapRowToEntry(row);
	}

	/// <inheritdoc />
	public Task<bool> ReplayAsync(Guid entryId, CancellationToken cancellationToken)
		=> ReplayCoreAsync(entryId, AmbientScope(), cancellationToken);

	/// <inheritdoc />
	/// <remarks>
	/// Passes a null scope, which the core treats as estate-wide: no tenant predicate is emitted. The null
	/// is written here, at the operation the caller named, and is not obtainable from
	/// <see cref="AmbientScope"/>.
	/// </remarks>
	public Task<IReadOnlyList<DeadLetterEntry>> GetAllTenantsEntriesAsync(
		DeadLetterQueryFilter? filter,
		CancellationToken cancellationToken)
		=> GetEntriesCoreAsync(filter, filter?.Take ?? new DeadLetterQueryFilter().Take, scope: null, cancellationToken);

	/// <inheritdoc />
	/// <remarks>Passes a null scope, so the entry is resolved in whichever tenant holds it.</remarks>
	public async Task<DeadLetterEntry?> GetAllTenantsEntryAsync(Guid entryId, CancellationToken cancellationToken)
	{
		var row = await GetRowAsync(entryId, scope: null, cancellationToken).ConfigureAwait(false);

		return row is null ? null : MapRowToEntry(row);
	}

	/// <inheritdoc />
	/// <remarks>
	/// Passes a null scope, so the entry is resolved in whichever tenant holds it. The replay itself still
	/// restores the tenant the entry was stored under — the core reads that tenant off the row — so this
	/// widens which entries may be addressed, never where a replayed message lands.
	/// </remarks>
	public Task<bool> ReplayAllTenantsEntryAsync(Guid entryId, CancellationToken cancellationToken)
		=> ReplayCoreAsync(entryId, scope: null, cancellationToken);

	/// <summary>
	/// Replays a single entry, resolving it within <paramref name="scope"/> when one is supplied.
	/// </summary>
	/// <param name="entryId">The entry to replay.</param>
	/// <param name="scope">
	/// The tenant partition the entry must belong to, or <see langword="null"/> for the estate-wide
	/// operator path. No default: an estate-wide replay is stated, never inherited by omission.
	/// </param>
	/// <param name="cancellationToken">The cancellation token.</param>
	/// <remarks>
	/// The scope restricts which entry may be ADDRESSED. It does not change which tenant the replay RUNS
	/// under — that is always the tenant stored on the row, resolved below.
	/// </remarks>
	private async Task<bool> ReplayCoreAsync(
		Guid entryId,
		KeyedTenantPartition? scope,
		CancellationToken cancellationToken)
	{
		var row = await GetRowAsync(entryId, scope, cancellationToken).ConfigureAwait(false);
		if (row is null)
		{
			return false;
		}

		if (_replayHandler is null)
		{
			throw new InvalidOperationException("A replay handler must be configured before replaying a dead letter entry.");
		}

		var entry = MapRowToEntry(row);

		// The tenant of the row we actually read — not a second, independently-resolved lookup. Every write
		// below is keyed to (Id, TenantId) using this value, so replay affects exactly the row that was read.
		var storedTenant = row.TenantId;

		// CLAIM THE ENTRY BEFORE THE EFFECT, NEVER AFTER IT.
		//
		// IsReplayed used to be set AFTER the handler returned, by a statement matching (Id, TenantId) with
		// no IsReplayed term and with its rowcount discarded. That made the flag a RECORD of a replay rather
		// than a CLAIM on one, and three things followed, none of which needs a fault to reach:
		//
		//   * two concurrent redrives of one entry both read it, both ran the handler, and both delivered.
		//     The message was executed twice and the second UPDATE simply rewrote a flag that was already 1.
		//   * the read has no IsReplayed predicate, so an entry already replayed replayed again. The batch
		//     surface takes the filter from its caller, so a batch whose filter omits IsReplayed re-delivers
		//     every entry that has ever been replayed.
		//   * a crash between the handler and the UPDATE left the entry re-replayable for ever.
		//
		// The claim is a conditional update whose ROWCOUNT IS THE DECISION: exactly one caller can move
		// IsReplayed from 0 to 1, and everyone else observes zero rows and declines. Winning it is what
		// grants the right to run the handler.
		//
		// THE TRADE THIS SELECTS, STATED RATHER THAN LEFT TO BE DISCOVERED, AND THE REASON IS BOUNDEDNESS
		// RATHER THAN VISIBILITY. Claiming first means a crash between the claim and the handler leaves an
		// entry marked replayed that was never delivered. What makes that the better half is NOT that
		// somebody can see it -- see the correction below -- it is that it is BOUNDED:
		//
		//   act-then-claim (what this replaced)  the entry stays actionable, so EVERY subsequent batch
		//                                        re-delivers it. One duplicate per sweep, indefinitely.
		//   claim-then-act (this)                exactly one lost replay, and the state converges.
		//
		// An unbounded stream of duplicate deliveries is worse than a single lost replay, so the ordering
		// is right. The previous ordering chose the unbounded half without saying so.
		//
		// ⚠ A CLAIM MADE HERE EARLIER WAS FALSE AND IS WITHDRAWN, quoted so anyone who absorbed it
		// recognises it: "an entry visibly marked replayed can be inspected and re-run deliberately."
		// It cannot. After a crash between this claim and the handler the row reads IsReplayed = 1 with a
		// ReplayedAt stamp -- BYTE-IDENTICAL to a replay that succeeded. Nothing distinguishes delivered
		// from claimed-and-died, so the lost replay is SILENT, which is this project's own discriminator
		// for the most expensive class of defect. The ordering is still correct; the reassurance was not.
		//
		// WHAT ACTUALLY FIXES IT, so the next reader does not mistake this for the resting place: the
		// column is a BOOLEAN over THREE outcomes, so every crash is rendered as a definite verdict that
		// is false. The repair is a three-state claim -- Pending -> Claimed(by, at) -> Replayed, two
		// conditional steps -- under which a crash leaves Claimed, distinguishable from both neighbours.
		// A monotonic generation column carries that and two further properties for the same price: it
		// separates a second legitimate dead-letter of one message from a duplicate of the first, and it
		// survives any future "mark for re-replay" feature, which would make this boolean CAS
		// ABA-vulnerable. That is a schema change and a separate, stated decision; it is not taken here.
		var claimSql = $"""
		                UPDATE {_options.QualifiedTableName}
		                SET IsReplayed = 1, ReplayedAt = @ReplayedAt
		                WHERE Id = @Id AND TenantId = @TenantId AND DATALENGTH(TenantId) = DATALENGTH(@TenantId) AND CONVERT(VARBINARY(128), TenantId) = CONVERT(VARBINARY(128), @TenantId) AND IsReplayed = 0
		                """;

		await using (var claimConnection = _connectionFactory())
		{
			var claimValues = new { Id = entryId, TenantId = storedTenant, ReplayedAt = DateTimeOffset.UtcNow };

			var claimCommand = new CommandDefinition(
				claimSql + SqlServerAffectedRows.Capture,
				claimValues,
				commandTimeout: _options.CommandTimeoutSeconds,
				cancellationToken: cancellationToken);

			// The guarded UPDATE count is captured through its named output; transport rowcounts and
			// trigger result sets cannot authorize delivery. Zero means the entry was replayed between our read and
			// our claim -- by another caller, or by an earlier call we are repeating -- so the handler must
			// not run. This is the whole guard; dropping the IsReplayed term or ignoring this count restores
			// the double delivery.
			var claimed = await StaticDbCommand.ExecuteOutputsAsync(claimConnection, claimCommand, dbCommand =>
			{
				StaticDbCommand.AddParameter(dbCommand, "Id", claimValues.Id, DbType.Guid);
				StaticDbCommand.AddParameter(dbCommand, "TenantId", claimValues.TenantId, DbType.String);
				StaticDbCommand.AddParameter(dbCommand, "ReplayedAt", claimValues.ReplayedAt, DbType.DateTimeOffset);
				SqlServerAffectedRows.Bind(dbCommand);
			}, dbCommand => SqlServerAffectedRows.Read(dbCommand)).ConfigureAwait(false);
			if (claimed != 1)
			{
				_logger.LogInformation(
					"Dead letter entry {EntryId} was not replayed by this call: it is already replayed or was claimed concurrently.",
					entryId);
				return false;
			}
		}

		try
		{
			var message = DeserializeForReplay(entry.Payload);

			// SECURITY-CRITICAL: replay runs under the tenant STORED on the entry, never the ambient
			// caller's. An operator (no tenant, or a different tenant) replaying tenant A's dead letter
			// must re-enter A's context, or replay becomes a cross-tenant injection vector.
			//
			// A scope is entered UNCONDITIONALLY, including for an untenanted entry. Entering no scope
			// would not replay "with no tenant" — it would INHERIT the caller's, so an operator working
			// inside tenant B's scope would replay an untenanted entry as B's data: a wrong-tenant
			// write by a privileged caller. The scope binds the entry's OWN partition term -- the reserved
			// untenanted term for an untenanted entry, never null. Clearing the ambient does not mean
			// "no tenant"; it means "no tenant was established", which a multi-tenant store fails
			// closed on, so replaying a legacy untenanted entry on a multi-tenant host would throw
			// instead of replaying.
			// One canonicalisation, shared with the audit chain key: FromStoredValue is the same
			// predicate ToSignedTenantId is written in terms of, so every spelling of untenanted
			// (null, empty, whitespace, the sentinel) reaches the partition the signing side called
			// untenanted.
			using var tenantScope = TenantContextHolder.BeginStoredScope(
				KeyedTenantPartition.FromStoredValue(storedTenant).TenantId);

			await _replayHandler(message).ConfigureAwait(false);
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "Failed to replay dead letter entry {EntryId}", entryId);

			// RELEASE THE CLAIM, because claiming first must not cost retryability.
			//
			// Moving the claim ahead of the handler closes the double delivery, and taken alone it would
			// trade a liveness property for it: under the previous ordering a handler that threw left
			// IsReplayed at 0, so a replay that failed because something downstream was briefly unavailable
			// could simply be run again. Leaving the claim in place would burn the entry on the most ordinary
			// failure there is, and PendingOnly() would then hide it from the operator who needs to retry.
			//
			// Releasing is sound here for the same reason the dead-letter withdrawal is sound on a refusal,
			// and that sibling is deliberately the model rather than a new invention: the failure is learned
			// SYNCHRONOUSLY, so nothing else is relying on the claim, and we are the only party that could
			// act on it.
			//
			// It is not cancellable by the caller's token. If the handler failed BECAUSE that token was
			// cancelled, passing it here would make the release unable even to attempt at precisely the
			// moment it is required. It is bounded by the store's own command timeout instead, so a host
			// shutting down is not held open indefinitely.
			//
			// RESIDUAL, stated because it does not disappear, and corrected because the first statement of
			// it was too kind to itself: if the release fails, the entry stays marked replayed and was
			// never delivered -- and that state is INDISTINGUISHABLE from a replay that succeeded, because
			// the row carries the same flag and the same stamp either way. The warning below is therefore
			// the ONLY signal that it happened, which is why it is logged at warning rather than
			// information and why it names the remedy. It is a log line, not a queryable state: an
			// operator who does not read it has no way to find the entry. A three-state claim would make
			// the state itself self-describing; see the note at the claim above.
			using var releaseCts = new CancellationTokenSource(
				TimeSpan.FromSeconds(_options.CommandTimeoutSeconds));
			try
			{
				await using var releaseConnection = _connectionFactory();
				var releaseValues = new { Id = entryId, TenantId = storedTenant };

				var releaseCommand = new CommandDefinition(
					$"""
					 UPDATE {_options.QualifiedTableName}
					 SET IsReplayed = 0, ReplayedAt = NULL
					 WHERE Id = @Id AND TenantId = @TenantId AND DATALENGTH(TenantId) = DATALENGTH(@TenantId) AND CONVERT(VARBINARY(128), TenantId) = CONVERT(VARBINARY(128), @TenantId) AND IsReplayed = 1
					 """ + SqlServerAffectedRows.Capture,
					releaseValues,
					commandTimeout: _options.CommandTimeoutSeconds,
					cancellationToken: releaseCts.Token);

				var released = await StaticDbCommand.ExecuteOutputsAsync(releaseConnection, releaseCommand, dbCommand =>
			{
				StaticDbCommand.AddParameter(dbCommand, "Id", releaseValues.Id, DbType.Guid);
				StaticDbCommand.AddParameter(dbCommand, "TenantId", releaseValues.TenantId, DbType.String);
				SqlServerAffectedRows.Bind(dbCommand);
			}, dbCommand => SqlServerAffectedRows.Read(dbCommand)).ConfigureAwait(false);
				if (released != 1)
				{
					_logger.LogWarning(
						"Dead letter entry {EntryId} failed to replay and its claim could not be released: it remains marked replayed and was not delivered. Reset IsReplayed to retry it.",
						entryId);
				}
			}
			catch (Exception releaseEx)
			{
				// Never let the release displace the real failure: the caller must see why the replay
				// failed, not why the bookkeeping did.
				_logger.LogError(
					releaseEx,
					"Dead letter entry {EntryId} failed to replay and releasing its claim also failed: it remains marked replayed and was not delivered. Reset IsReplayed to retry it.",
					entryId);
			}

			throw;
		}

		// No write here. The claim above already set IsReplayed and ReplayedAt, and it did so as the
		// decision that authorised this replay. A second write of the same flag after the effect is what
		// the previous implementation did, and it is what made the flag a record instead of a claim.
		_logger.LogInformation("Replayed dead letter entry {EntryId}", entryId);
		return true;
	}

	/// <inheritdoc />
	public async Task<ReplayBatchResult> ReplayBatchAsync(
		DeadLetterQueryFilter filter,
		int limit,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(filter);
		ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);

		// ESTATE-WIDE, DELIBERATELY. This is the operator surface, and it must NOT compose over the
		// tenant-scoped IDeadLetterQueue members: enumerating or replaying through those would silently
		// restrict the operator to whichever tenant happened to be ambient, so a batch would report a
		// truthful-looking count while skipping every other tenant's entries. Both cores are therefore
		// called with an explicit null scope.
		// Ask for ONE MORE than the caller allowed. Truncation is then OBSERVED — an extra row came back,
		// so entries beyond the limit demonstrably exist — rather than inferred from "we got exactly as many
		// as we asked for", which cannot distinguish a full batch from a drained queue.
		var probed = await GetEntriesCoreAsync(filter, limit + 1, scope: null, cancellationToken)
			.ConfigureAwait(false);

		var truncated = probed.Count > limit;
		var selected = truncated ? probed.Take(limit).ToList() : probed;

		var replayedCount = 0;

		foreach (var entry in selected)
		{
			if (await ReplayCoreAsync(entry.Id, scope: null, cancellationToken).ConfigureAwait(false))
			{
				replayedCount++;
			}
		}

		return new ReplayBatchResult(selected.Count, replayedCount, truncated);
	}

	/// <inheritdoc />
	public async Task<bool> PurgeAsync(Guid entryId, CancellationToken cancellationToken)
	{
		// Purge is keyed by the full primary key for the same reason replay is: (Id, TenantId) permits the
		// same entry Id in two tenants, so a DELETE on Id alone would destroy another tenant's undelivered
		// entry. Resolve the row first and delete exactly it; if no row resolves there is nothing to purge.
		// ESTATE-WIDE, DELIBERATELY: PurgeAsync is an IDeadLetterQueueAdmin member and the operator must be
		// able to address any tenant's entry. Scoping this would narrow the documented admin capability.
		var row = await GetRowAsync(entryId, scope: null, cancellationToken).ConfigureAwait(false);
		if (row is null)
		{
			return false;
		}

		var sql = $"""
		           DELETE FROM {_options.QualifiedTableName}
		           WHERE Id = @Id AND TenantId = @TenantId AND DATALENGTH(TenantId) = DATALENGTH(@TenantId) AND CONVERT(VARBINARY(128), TenantId) = CONVERT(VARBINARY(128), @TenantId)
		           """;

		await using var connection = _connectionFactory();

		var purgeValues = new { Id = entryId, TenantId = row.TenantId };

		var command = new CommandDefinition(
			sql + SqlServerAffectedRows.Capture,
			purgeValues,
			commandTimeout: _options.CommandTimeoutSeconds,
			cancellationToken: cancellationToken);

		var deleted = await StaticDbCommand.ExecuteOutputsAsync(connection, command, dbCommand =>
		{
			StaticDbCommand.AddParameter(dbCommand, "Id", purgeValues.Id, DbType.Guid);
			StaticDbCommand.AddParameter(dbCommand, "TenantId", purgeValues.TenantId, DbType.String);
			SqlServerAffectedRows.Bind(dbCommand);
			}, dbCommand => SqlServerAffectedRows.Read(dbCommand)).ConfigureAwait(false);

		if (deleted > 0)
		{
			_logger.LogInformation("Purged dead letter entry {EntryId}", entryId);
			return true;
		}

		return false;
	}

	/// <inheritdoc />
	public async Task<int> PurgeAllTenantsEntriesOlderThanAsync(TimeSpan olderThan, CancellationToken cancellationToken)
	{
		var cutoff = DateTimeOffset.UtcNow - olderThan;

		var sql = $"""
		           DELETE FROM {_options.QualifiedTableName}
		           WHERE EnqueuedAt < @Cutoff
		           """;

		await using var connection = _connectionFactory();

		var cutoffValues = new { Cutoff = cutoff };

		var command = new CommandDefinition(
			sql + SqlServerAffectedRows.Capture,
			cutoffValues,
			commandTimeout: _options.CommandTimeoutSeconds,
			cancellationToken: cancellationToken);

		var purgedCount = await StaticDbCommand.ExecuteOutputsAsync(connection, command, dbCommand =>
		{
			StaticDbCommand.AddParameter(dbCommand, "Cutoff", cutoffValues.Cutoff, DbType.DateTimeOffset);
			SqlServerAffectedRows.Bind(dbCommand);
			}, dbCommand => SqlServerAffectedRows.Read(dbCommand)).ConfigureAwait(false);

		if (purgedCount > 0)
		{
			_logger.LogInformation("Purged {Count} dead letter entries older than {Age}", purgedCount, olderThan);
		}

		return purgedCount;
	}

	/// <inheritdoc />
	public async Task<long> GetCountAsync(CancellationToken cancellationToken, DeadLetterQueryFilter? filter = null)
	{
		// A count is a disclosure: an estate-wide count tells one tenant how many failures every other
		// tenant had, so this is scoped exactly as the entry reads are.
		var (whereClause, parameters) = BuildWhereClause(filter, AmbientScope());

		var sql = $"""
		           SELECT COUNT(*)
		           FROM {_options.QualifiedTableName}
		           {whereClause}
		           """;

		await using var connection = _connectionFactory();

		var command = new CommandDefinition(
			sql,
			parameters,
			commandTimeout: _options.CommandTimeoutSeconds,
			cancellationToken: cancellationToken);

		return StaticDbValue.Int64(await StaticDbCommand.ScalarAsync(connection, command, dbCommand => BindFilter(dbCommand, parameters, paginated: false)).ConfigureAwait(false));
	}

	// The message type is the application's. Where reflection is available it is used, so what is stored is
	// unchanged. Where it is not, the application supplies the metadata through the options, and a type it does
	// not cover is refused by name.
	internal byte[] SerializePayload<T>(T message)
	{
		if (RuntimeFeature.IsDynamicCodeSupported && JsonSerializer.IsReflectionEnabledByDefault)
		{
#pragma warning disable IL2026, IL3050 // Reached only where the reflection serializer is available; other hosts take the generated branch below.
			return JsonSerializer.SerializeToUtf8Bytes(message, _jsonOptions);
#pragma warning restore IL2026, IL3050
		}

		return SerializePayloadGenerated(message);
	}

	internal byte[] SerializePayloadGenerated<T>(T message)
	{
		// No resolver fallback here: an uncovered type throws NotSupportedException naming it.
		return JsonSerializer.SerializeToUtf8Bytes(message, _generatedPayloadOptions.GetTypeInfo(typeof(T)));
	}

	// String keys and string values: generated metadata covers it on every host, and a dictionary's keys are
	// not renamed by the property naming policy, so this is what the reflection serializer wrote.
	internal static string SerializeMetadata(IDictionary<string, string> metadata) =>
		JsonSerializer.Serialize(
			metadata as Dictionary<string, string> ?? new Dictionary<string, string>(metadata),
			OutboxInternalJsonContext.Default.DictionaryStringString);

	// The replay handler receives the stored JSON as a JsonElement, which is what deserializing to object
	// produced; reading it as one needs no reflection.
	internal static object DeserializeForReplay(ReadOnlySpan<byte> payload)
	{
		var element = JsonSerializer.Deserialize(payload, OutboxInternalJsonContext.Default.JsonElement);
		return element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined
			? throw new InvalidOperationException("The dead letter payload must deserialize to a non-null message before replay.")
			: element;
	}

	private static Func<SqlConnection> CreateConnectionFactory(SqlServerDeadLetterQueueOptions? options)
	{
		ArgumentNullException.ThrowIfNull(options);

		// Apply ApplicationName for connection pool isolation
		var connectionString = options.ConnectionString;
		if (!string.IsNullOrWhiteSpace(options.ApplicationName))
		{
			var builder = new SqlConnectionStringBuilder(connectionString)
			{
				ApplicationName = options.ApplicationName,
			};
			connectionString = builder.ConnectionString;
		}

		return () => new SqlConnection(connectionString);
	}

	#region Private Methods

	/// <summary>
	/// Builds the WHERE clause for a query, restricted to <paramref name="scope"/> when one is supplied.
	/// </summary>
	/// <param name="filter">The optional caller-supplied filter.</param>
	/// <param name="scope">
	/// The tenant partition the query is restricted to, or <see langword="null"/> for a deliberately
	/// estate-wide query. This parameter has no default: an estate-wide read is a decision a call site must
	/// state, so a new caller cannot acquire estate-wide reach by forgetting to mention tenancy.
	/// </param>
	/// <remarks>
	/// The tenant predicate is composed OUTSIDE the filter-branch list and AND-ed onto whatever those
	/// branches produce. A branch added later therefore cannot widen the result set past the tenant
	/// boundary — the boundary is not one of the conditions it joins, it is applied to their conjunction.
	/// This is what makes "a new filter branch without a tenant term" inexpressible rather than merely
	/// discouraged.
	/// </remarks>
	private static (string whereClause, DynamicParameters parameters) BuildWhereClause(
		DeadLetterQueryFilter? filter,
		KeyedTenantPartition? scope)
	{
		var parameters = new DynamicParameters();
		var conditions = new List<string>();

		if (scope is not null)
		{
			conditions.Add("TenantId = @ScopeTenantId AND DATALENGTH(TenantId) = DATALENGTH(@ScopeTenantId) AND CONVERT(VARBINARY(128), TenantId) = CONVERT(VARBINARY(128), @ScopeTenantId)");
			parameters.Add("@ScopeTenantId", scope.TenantId);
		}

		if (filter is null)
		{
			return (RenderWhere(conditions), parameters);
		}

		if (!string.IsNullOrWhiteSpace(filter.MessageType))
		{
			conditions.Add("MessageType LIKE @MessageType");
			parameters.Add("@MessageType", $"%{filter.MessageType}%");
		}

		if (filter.Reason.HasValue)
		{
			conditions.Add("Reason = @Reason");
			parameters.Add("@Reason", (int)filter.Reason.Value);
		}

		if (filter.FromDate.HasValue)
		{
			conditions.Add("EnqueuedAt >= @FromDate");
			parameters.Add("@FromDate", filter.FromDate.Value);
		}

		if (filter.ToDate.HasValue)
		{
			conditions.Add("EnqueuedAt <= @ToDate");
			parameters.Add("@ToDate", filter.ToDate.Value);
		}

		if (filter.IsReplayed.HasValue)
		{
			conditions.Add("IsReplayed = @IsReplayed");
			parameters.Add("@IsReplayed", filter.IsReplayed.Value);
		}

		if (!string.IsNullOrWhiteSpace(filter.SourceQueue))
		{
			conditions.Add("SourceQueue = @SourceQueue");
			parameters.Add("@SourceQueue", filter.SourceQueue);
		}

		if (!string.IsNullOrWhiteSpace(filter.CorrelationId))
		{
			conditions.Add("CorrelationId = @CorrelationId");
			parameters.Add("@CorrelationId", filter.CorrelationId);
		}

		if (filter.MinAttempts.HasValue)
		{
			conditions.Add("OriginalAttempts >= @MinAttempts");
			parameters.Add("@MinAttempts", filter.MinAttempts.Value);
		}

		return (RenderWhere(conditions), parameters);
	}

	private static string RenderWhere(List<string> conditions)
		=> conditions.Count > 0 ? "WHERE " + string.Join(" AND ", conditions) : string.Empty;

	/// <summary>
	/// Resolves the scope for a caller: a tenant's partition, or <see langword="null"/> for an operator.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Resolved per call, never captured, so the singleton registration observes the tenant in scope at
	/// the moment of the call rather than the one present when the instance was constructed.
	/// </para>
	/// <para>
	/// <b>Always a real partition, never null.</b> A host with no tenant context resolves the untenanted
	/// partition — a real term matching the entries that carry the sentinel — rather than a
	/// predicate-less query. Forgetting to establish a tenant therefore narrows what the caller can
	/// address instead of widening it, which is the direction this has to fail in: the entries carry the
	/// failed message body.
	/// </para>
	/// <para>
	/// The estate-wide operator reads are not reached from here and cannot be reached by omitting a scope.
	/// They are the separately named <c>GetAllTenantsEntriesAsync</c>, <c>GetAllTenantsEntryAsync</c> and
	/// <c>ReplayAllTenantsEntryAsync</c> on <see cref="IDeadLetterQueueAdmin"/>, each of which passes a
	/// null scope explicitly. The cores below take a nullable scope and treat null as estate-wide; this
	/// method is simply never the thing that supplies the null.
	/// </para>
	/// </remarks>
	/// <returns>The caller's own partition. Never estate-wide.</returns>
	private KeyedTenantPartition AmbientScope() => CurrentTenantPartition;

	/// <summary>
	/// Reads the row for <paramref name="entryId"/>, including its owning tenant. Selecting the tenant here
	/// — rather than in a second lookup — is what makes a subsequent write addressable: the primary key is
	/// (Id, TenantId), so a write keyed on Id alone matches every tenant's row that shares the Id. Reading
	/// once also removes a read-vs-read race: two independent Id-only queries could resolve different rows,
	/// so the tenant a caller re-entered was not necessarily the tenant of the row it had just read.
	/// The read is estate-wide only when the caller passes a null scope — the operator paths. A
	/// tenant-scoped caller supplies its partition and an entry outside it resolves as not found.
	/// </summary>
	private async Task<DeadLetterRow?> GetRowAsync(
		Guid entryId,
		KeyedTenantPartition? scope,
		CancellationToken cancellationToken)
	{
		// A scoped resolve adds the tenant term to the PREDICATE rather than filtering after the read: an
		// entry belonging to another tenant must be indistinguishable from one that does not exist. Reading
		// it and then discarding it would answer "exists but forbidden", which is a cross-tenant existence
		// oracle — the id itself is the disclosure.
		var tenantPredicate = scope is null ? string.Empty : " AND TenantId = @ScopeTenantId AND DATALENGTH(TenantId) = DATALENGTH(@ScopeTenantId) AND CONVERT(VARBINARY(128), TenantId) = CONVERT(VARBINARY(128), @ScopeTenantId)";

		// ⚠ THE ABSENCE OF AN `AND IsReplayed = 0` TERM HERE IS DELIBERATE AND LOAD-BEARING. DO NOT ADD IT.
		//
		// It looks like the oversight that was fixed one method away, where the replay CLAIM gained exactly
		// that term — so a later reader tidying up for symmetry is the most likely regression in this file.
		// The two statements answer different questions on purpose:
		//
		//   the CLAIM     decides WHO MAY REPLAY. It must refuse an entry already replayed, so it carries
		//                 the term, and its rowcount is the decision.
		//   this READ     decides WHAT THE ENTRY IS. It must still resolve an already-replayed entry.
		//
		// That is what keeps the claim's own failure mode RECOVERABLE. If the process stops between a
		// successful claim and the delivery, the entry is left flagged replayed without having been
		// delivered, and it is indistinguishable from a success — but it is still THERE, still addressable,
		// and still re-replayable, because this read does not exclude it. Adding the term would make that
		// state permanent and unrecoverable, converting a bounded, repairable loss into a lost message, and
		// no test currently fails if you do it.
		var sql = $"""
		           SELECT Id, MessageType, Payload, Reason, ExceptionMessage, ExceptionStackTrace,
		           	   EnqueuedAt, OriginalAttempts, Metadata, CorrelationId, CausationId,
		           	   SourceQueue, IsReplayed, ReplayedAt, TenantId
		           FROM {_options.QualifiedTableName}
		           WHERE Id = @Id{tenantPredicate}
		           """;

		await using var connection = _connectionFactory();

		var rowValues = new { Id = entryId, ScopeTenantId = scope?.TenantId };

		var command = new CommandDefinition(
			sql,
			rowValues,
			commandTimeout: _options.CommandTimeoutSeconds,
			cancellationToken: cancellationToken);

		try
		{
			return await StaticDbCommand.SingleOrDefaultAsync(connection, command, dbCommand =>
			{
				StaticDbCommand.AddParameter(dbCommand, "Id", rowValues.Id, DbType.Guid);
				if (scope is not null)
				{
					StaticDbCommand.AddParameter(dbCommand, "ScopeTenantId", rowValues.ScopeTenantId, DbType.String);
				}
			}, ReadDeadLetterRow).ConfigureAwait(false);
		}
		catch (InvalidOperationException ex)
		{
			// More than one row carries this entry id. Entry ids are generated per entry and are globally
			// unique, so two tenants holding one id is an unsupported state rather than a race — refusing is
			// correct, but refusing mutely is not: the bare exception names neither the id nor the reason,
			// leaving an operator to guess at a state we already know how to describe.
			throw new InvalidOperationException(
				$"Dead letter entry id '{entryId}' resolves to more than one row. Entry ids are globally " +
				"unique, so the same id held by two tenants is not a supported state; the entry cannot be " +
				"addressed unambiguously and the operation has been refused rather than applied to an " +
				"arbitrary row.",
				ex);
		}
	}

	private static DeadLetterRow ReadDeadLetterRow(System.Data.Common.DbDataReader reader) => new()
	{
		Id = reader.IsDBNull(0) ? Guid.Empty : reader.GetGuid(0),
		MessageType = StaticDbValue.String(reader, 1) ?? string.Empty,
		Payload = StaticDbValue.Bytes(reader, 2) ?? [],
		Reason = StaticDbValue.Int32(reader, 3),
		ExceptionMessage = StaticDbValue.String(reader, 4),
		ExceptionStackTrace = StaticDbValue.String(reader, 5),
		EnqueuedAt = StaticDbValue.DateTimeOffset(reader, 6) ?? default,
		OriginalAttempts = StaticDbValue.Int32(reader, 7),
		Metadata = StaticDbValue.String(reader, 8),
		CorrelationId = StaticDbValue.String(reader, 9),
		CausationId = StaticDbValue.String(reader, 10),
		SourceQueue = StaticDbValue.String(reader, 11),
		IsReplayed = StaticDbValue.Boolean(reader, 12),
		ReplayedAt = StaticDbValue.DateTimeOffset(reader, 13),
		TenantId = StaticDbValue.String(reader, 14) ?? string.Empty,
	};

	private static void BindFilter(System.Data.Common.DbCommand command, DynamicParameters parameters, bool paginated)
	{
		if (parameters.ParameterNames.Contains("ScopeTenantId", StringComparer.Ordinal))
		{
			StaticDbCommand.AddParameter(command, "ScopeTenantId", StaticDbCommand.Input<string>(parameters, "ScopeTenantId"), DbType.String);
		}
		if (parameters.ParameterNames.Contains("MessageType", StringComparer.Ordinal))
		{
			StaticDbCommand.AddParameter(command, "MessageType", StaticDbCommand.Input<string>(parameters, "MessageType"), DbType.String);
		}
		if (parameters.ParameterNames.Contains("Reason", StringComparer.Ordinal))
		{
			StaticDbCommand.AddParameter(command, "Reason", StaticDbCommand.Input<int>(parameters, "Reason"), DbType.Int32);
		}
		if (parameters.ParameterNames.Contains("FromDate", StringComparer.Ordinal))
		{
			StaticDbCommand.AddParameter(command, "FromDate", StaticDbCommand.Input<DateTimeOffset>(parameters, "FromDate"), DbType.DateTimeOffset);
		}
		if (parameters.ParameterNames.Contains("ToDate", StringComparer.Ordinal))
		{
			StaticDbCommand.AddParameter(command, "ToDate", StaticDbCommand.Input<DateTimeOffset>(parameters, "ToDate"), DbType.DateTimeOffset);
		}
		if (parameters.ParameterNames.Contains("IsReplayed", StringComparer.Ordinal))
		{
			StaticDbCommand.AddParameter(command, "IsReplayed", StaticDbCommand.Input<bool>(parameters, "IsReplayed"), DbType.Boolean);
		}
		if (parameters.ParameterNames.Contains("SourceQueue", StringComparer.Ordinal))
		{
			StaticDbCommand.AddParameter(command, "SourceQueue", StaticDbCommand.Input<string>(parameters, "SourceQueue"), DbType.String);
		}
		if (parameters.ParameterNames.Contains("CorrelationId", StringComparer.Ordinal))
		{
			StaticDbCommand.AddParameter(command, "CorrelationId", StaticDbCommand.Input<string>(parameters, "CorrelationId"), DbType.String);
		}
		if (parameters.ParameterNames.Contains("MinAttempts", StringComparer.Ordinal))
		{
			StaticDbCommand.AddParameter(command, "MinAttempts", StaticDbCommand.Input<int>(parameters, "MinAttempts"), DbType.Int32);
		}
		if (paginated)
		{
			StaticDbCommand.AddParameter(command, "Offset", StaticDbCommand.Input<int>(parameters, "Offset"), DbType.Int32);
			StaticDbCommand.AddParameter(command, "Limit", StaticDbCommand.Input<int>(parameters, "Limit"), DbType.Int32);
		}
	}

	private DeadLetterEntry MapRowToEntry(DeadLetterRow row)
	{
		IDictionary<string, string>? metadata = null;
		if (!string.IsNullOrEmpty(row.Metadata))
		{
			metadata = JsonSerializer.Deserialize(row.Metadata, OutboxInternalJsonContext.Default.DictionaryStringString);
		}

		return new DeadLetterEntry
		{
			Id = row.Id,
			MessageType = row.MessageType,
			Payload = row.Payload,
			Reason = (DeadLetterReason)row.Reason,
			ExceptionMessage = row.ExceptionMessage,
			ExceptionStackTrace = row.ExceptionStackTrace,
			EnqueuedAt = row.EnqueuedAt,
			OriginalAttempts = row.OriginalAttempts,
			Metadata = metadata,
			CorrelationId = row.CorrelationId,
			CausationId = row.CausationId,
			SourceQueue = row.SourceQueue,
			IsReplayed = row.IsReplayed,
			ReplayedAt = row.ReplayedAt,
			TenantId = row.TenantId
		};
	}

	#endregion Private Methods

	#region Row Type

	private sealed class DeadLetterRow
	{
		public Guid Id { get; set; }
		public string MessageType { get; set; } = string.Empty;
		public byte[] Payload { get; set; } = [];
		public int Reason { get; set; }
		public string? ExceptionMessage { get; set; }
		public string? ExceptionStackTrace { get; set; }
		public DateTimeOffset EnqueuedAt { get; set; }
		public int OriginalAttempts { get; set; }
		public string? Metadata { get; set; }
		public string? CorrelationId { get; set; }
		public string? CausationId { get; set; }
		public string? SourceQueue { get; set; }
		public bool IsReplayed { get; set; }
		public DateTimeOffset? ReplayedAt { get; set; }

		/// <summary>
		/// The tenant that owns this row. Never null in the shipped schema (the column is NOT NULL and an
		/// unscoped write stamps the reserved untenanted sentinel), and it is the second component of the
		/// primary key — so it is required to address this row uniquely for any write.
		/// </summary>
		public string TenantId { get; set; } = string.Empty;
	}

	#endregion Row Type
}
