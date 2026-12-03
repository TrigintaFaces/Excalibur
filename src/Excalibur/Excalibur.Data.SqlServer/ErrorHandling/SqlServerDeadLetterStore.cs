// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using System.Data;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;

using Dapper;

using Excalibur.Data;
using Excalibur.Data.SqlServer.Diagnostics;
using Excalibur.Data.Validation;
using Excalibur.Dispatch;
using Excalibur.Dispatch.ErrorHandling;

using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using Polly;

namespace Excalibur.Data.SqlServer.ErrorHandling;

/// <summary>
/// SQL Server implementation of the dead letter store.
/// Uses IOptions pattern for configuration consistency with other SqlServer stores.
/// </summary>
public sealed partial class SqlServerDeadLetterStore : IDeadLetterStore, IDeadLetterStoreAdmin
{
	private readonly IAsyncPolicy _retryPolicy;
	private readonly string _connectionString;
	private readonly ILogger<SqlServerDeadLetterStore> _logger;
	private readonly string _schema;
	private readonly string _tableName;
	private readonly ITenantContext _tenantContext;
	/// <summary>
	/// Gets the tenant term this store runs under, resolved in one place so every statement it builds binds
	/// the same value. The context is a required dependency, so the term is decided identically on every
	/// path: the store cannot resolve one partition on write and a different one on read.
	/// </summary>
	private KeyedTenantPartition CurrentTenantPartition =>
		KeyedTenantPartition.FromContext(_tenantContext);


	/// <summary>
	/// Initializes a new instance of the <see cref="SqlServerDeadLetterStore" /> class.
	/// </summary>
	/// <param name="options"> The SQL Server dead letter options. </param>
	/// <param name="tenantContext">
	/// The ambient tenant context. Required: this store partitions rows by tenant, and it resolves that
	/// partition from here, so there is no state in which the partition is undecided. A single-tenant host
	/// receives the framework default context and operates as the one canonical tenant.
	/// </param>
	/// <param name="policyFactory">
	/// The provider's transient-fault policy factory. Required: it owns the classification of SQL
	/// error 1205 (deadlock victim) as transient, and a store that resolved it optionally would lose
	/// that classification for any consumer who did not register it.
	/// </param>
	/// <param name="logger"> The logger for diagnostic output. </param>
	public SqlServerDeadLetterStore(
		IOptions<SqlServerDeadLetterOptions> options,
		ITenantContext tenantContext,
		IDataAccessPolicyFactory policyFactory,
		ILogger<SqlServerDeadLetterStore> logger)
	{
		ArgumentNullException.ThrowIfNull(options);
		ArgumentNullException.ThrowIfNull(logger);
		// REQUIRED, not optional. The factory already classifies SQL error 1205 (deadlock victim) as
		// transient; a store that resolved it optionally would silently lose that classification for
		// any consumer who did not happen to register it, which is the shape this fix exists to remove.
		ArgumentNullException.ThrowIfNull(policyFactory);
		_retryPolicy = policyFactory.GetRetryPolicy();

		var opts = options.Value;
		ArgumentException.ThrowIfNullOrWhiteSpace(opts.ConnectionString);

		_connectionString = opts.ConnectionString;
		_schema = opts.SchemaName;
		_tableName = opts.TableName;

		// without a tenant predicate.
		ArgumentNullException.ThrowIfNull(tenantContext);
		_tenantContext = tenantContext;
		_logger = logger;

		SqlIdentifierValidator.ThrowIfInvalid(_schema, nameof(opts.SchemaName));
		SqlIdentifierValidator.ThrowIfInvalid(_tableName, nameof(opts.TableName));
	}

	/// <summary>
	/// Gets the tenant term bound by every statement this store emits: the ambient tenant, or the reserved
	/// untenanted sentinel when no tenant is resolved.
	/// </summary>
	/// <remarks>
	/// A dead-letter row holds the failed message body, so an unscoped read discloses one tenant's message
	/// content to another. Routed through <see cref="KeyedTenantPartition" />, which has no empty
	/// inhabitant, so the term is always concrete and a tenant-blind statement cannot arise by omission.
	/// </remarks>
	private string CurrentTenantTerm =>
		CurrentTenantPartition.TenantId;

	/// <inheritdoc />
	public async Task StoreAsync(DeadLetterMessage message, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(message);

		// The tenant is stamped from AMBIENT CONTEXT and is deliberately not a property of
		// DeadLetterMessage: a caller-supplied tenant could name someone else's, so the value that scopes
		// the row is never under the caller's control.
		const string sql = """
		                    INSERT INTO [{0}].[{1}] (
		                    Id, TenantId, MessageId, MessageType, MessageBody, MessageMetadata,
		                    Reason, ExceptionDetails, ProcessingAttempts, MovedToDeadLetterAt,
		                    FirstAttemptAt, LastAttemptAt, IsReplayed, ReplayedAt,
		                    SourceSystem, CorrelationId, Properties
		                    ) VALUES (
		                    @Id, @TenantId, @MessageId, @MessageType, @MessageBody, @MessageMetadata,
		                    @Reason, @ExceptionDetails, @ProcessingAttempts, @MovedToDeadLetterAt,
		                    @FirstAttemptAt, @LastAttemptAt, @IsReplayed, @ReplayedAt,
		                    @SourceSystem, @CorrelationId, @Properties
		                    )
		""";

		using var connection = CreateConnection();
		_ = await ExecuteAsync(_ => connection.ExecuteAsync(
			string.Format(CultureInfo.InvariantCulture, sql, _schema, _tableName),
			new
			{
				TenantId = CurrentTenantTerm,
				message.Id,
				message.MessageId,
				message.MessageType,
				message.MessageBody,
				message.MessageMetadata,
				message.Reason,
				message.ExceptionDetails,
				message.ProcessingAttempts,
				message.MovedToDeadLetterAt,
				message.FirstAttemptAt,
				message.LastAttemptAt,
				message.IsReplayed,
				message.ReplayedAt,
				message.SourceSystem,
				message.CorrelationId,
				Properties = JsonSerializer.Serialize(message.Properties, DeadLetterJsonContext.Default.DictionaryStringString),
			}), cancellationToken).ConfigureAwait(false);

		LogStoredDeadLetterMessage(message.MessageId, message.MessageType, message.Reason);
	}

	/// <inheritdoc />
	public async Task<DeadLetterMessage?> GetByIdAsync(string messageId, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);

		const string sql = """
		                    SELECT TOP 1 * FROM [{0}].[{1}]
		                    WHERE MessageId = @MessageId AND TenantId = @TenantId AND DATALENGTH(TenantId) = DATALENGTH(@TenantId)
		                    AND CONVERT(VARBINARY(128), TenantId) = CONVERT(VARBINARY(128), @TenantId)
		""";

		using var connection = CreateConnection();
		var result = await ExecuteAsync(_ => connection.QueryFirstOrDefaultAsync<DeadLetterMessageDto>(
			string.Format(CultureInfo.InvariantCulture, sql, _schema, _tableName),
			new { MessageId = messageId, TenantId = CurrentTenantTerm }), cancellationToken).ConfigureAwait(false);

		return result?.ToDeadLetterMessage();
	}

	/// <inheritdoc />
	public async Task<IEnumerable<DeadLetterMessage>> GetMessagesAsync(
		DeadLetterFilter filter,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(filter);

		// The tenant term is seeded as a MANDATORY clause rather than appended per-filter, so a filter that
		// specifies nothing still returns only the caller's own rows instead of the whole estate.
		var sql = $"""
		SELECT * FROM [{_schema}].[{_tableName}]
		            WHERE TenantId = @TenantId AND DATALENGTH(TenantId) = DATALENGTH(@TenantId)
		                    AND CONVERT(VARBINARY(128), TenantId) = CONVERT(VARBINARY(128), @TenantId)
		""";

		var parameters = new DynamicParameters();
		parameters.Add("TenantId", CurrentTenantTerm);

		if (!string.IsNullOrWhiteSpace(filter.MessageType))
		{
			sql += " AND MessageType = @MessageType";
			parameters.Add("MessageType", filter.MessageType);
		}

		if (!string.IsNullOrWhiteSpace(filter.Reason))
		{
			sql += " AND Reason LIKE @Reason";
			parameters.Add("Reason", $"%{filter.Reason}%");
		}

		if (filter.FromDate.HasValue)
		{
			sql += " AND MovedToDeadLetterAt >= @FromDate";
			parameters.Add("FromDate", filter.FromDate.Value);
		}

		if (filter.ToDate.HasValue)
		{
			sql += " AND MovedToDeadLetterAt <= @ToDate";
			parameters.Add("ToDate", filter.ToDate.Value);
		}

		if (filter.IsReplayed.HasValue)
		{
			sql += " AND IsReplayed = @IsReplayed";
			parameters.Add("IsReplayed", filter.IsReplayed.Value);
		}

		if (!string.IsNullOrWhiteSpace(filter.SourceSystem))
		{
			sql += " AND SourceSystem = @SourceSystem";
			parameters.Add("SourceSystem", filter.SourceSystem);
		}

		if (!string.IsNullOrWhiteSpace(filter.CorrelationId))
		{
			sql += " AND CorrelationId = @CorrelationId";
			parameters.Add("CorrelationId", filter.CorrelationId);
		}

		sql += " ORDER BY MovedToDeadLetterAt DESC OFFSET @Skip ROWS FETCH NEXT @MaxResults ROWS ONLY";

		parameters.Add("Skip", filter.Skip);
		parameters.Add("MaxResults", filter.MaxResults);

		using var connection = CreateConnection();
		var results = await ExecuteAsync(_ => connection.QueryAsync<DeadLetterMessageDto>(sql, parameters), cancellationToken).ConfigureAwait(false);

		return results.Select(static dto => dto.ToDeadLetterMessage());
	}

	/// <inheritdoc />
	/// <remarks>
	/// <para>
	/// <b>One statement, two answers, because a zero row count is ambiguous on its own.</b> The conditional
	/// UPDATE carries the not-replayed term, so its row count decides the claim; a zero could mean the
	/// message is absent or that it was already replayed, and the caller must do different things about
	/// those. The presence count resolves it in the same round trip rather than a second one that could
	/// observe a different state.
	/// </para>
	/// <para>
	/// <b>The aliases are unquoted PascalCase deliberately.</b> This store does not set Dapper's
	/// underscore matching, so snake_case aliases bind to nothing and every property of the result reads
	/// zero -- silently, with no error anywhere. Unquoted identifiers also fold, so these bind on both
	/// engines without any global setting.
	/// </para>
	/// </remarks>
	public async Task<DeadLetterReplayOutcome> MarkAsReplayedAsync(string messageId, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);

		const string sql = """
		                    UPDATE [{0}].[{1}]
		                    SET IsReplayed = 1, ReplayedAt = @ReplayedAt
		                    WHERE MessageId = @MessageId AND TenantId = @TenantId AND DATALENGTH(TenantId) = DATALENGTH(@TenantId)
		                    AND CONVERT(VARBINARY(128), TenantId) = CONVERT(VARBINARY(128), @TenantId) AND IsReplayed = 0;

		                    DECLARE @Claimed int = @@ROWCOUNT;

		                    SELECT CAST(@Claimed AS bigint) AS ClaimedCount,
		                           (SELECT COUNT_BIG(1) FROM [{0}].[{1}]
		                             WHERE MessageId = @MessageId AND TenantId = @TenantId AND DATALENGTH(TenantId) = DATALENGTH(@TenantId)
		                    AND CONVERT(VARBINARY(128), TenantId) = CONVERT(VARBINARY(128), @TenantId)) AS PresentCount;
		""";

		using var connection = CreateConnection();
		var verdict = await ExecuteAsync(_ => connection.QuerySingleAsync<ReplayClaimVerdict>(new CommandDefinition(
			string.Format(CultureInfo.InvariantCulture, sql, _schema, _tableName),
			new { MessageId = messageId, ReplayedAt = DateTimeOffset.UtcNow, TenantId = CurrentTenantTerm },
			cancellationToken: cancellationToken)), cancellationToken).ConfigureAwait(false);

		if (verdict.ClaimedCount > 0)
		{
			LogMarkedDeadLetterMessageAsReplayed(messageId);
		}

		return verdict.ToOutcome();
	}

	/// <inheritdoc />
	public async Task ReleaseReplayClaimAsync(string messageId, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);

		const string sql = """
		                    UPDATE [{0}].[{1}]
		                    SET IsReplayed = 0, ReplayedAt = NULL
		                    WHERE MessageId = @MessageId AND TenantId = @TenantId AND DATALENGTH(TenantId) = DATALENGTH(@TenantId)
		                    AND CONVERT(VARBINARY(128), TenantId) = CONVERT(VARBINARY(128), @TenantId) AND IsReplayed = 1
		""";

		using var connection = CreateConnection();
		_ = await ExecuteAsync(_ => connection.ExecuteAsync(new CommandDefinition(
			string.Format(CultureInfo.InvariantCulture, sql, _schema, _tableName),
			new { MessageId = messageId, TenantId = CurrentTenantTerm },
			cancellationToken: cancellationToken)), cancellationToken).ConfigureAwait(false);
	}

	/// <inheritdoc />
	public async Task<bool> DeleteAsync(string messageId, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);

		const string sql = """
		                    DELETE FROM [{0}].[{1}]
		                    WHERE MessageId = @MessageId AND TenantId = @TenantId AND DATALENGTH(TenantId) = DATALENGTH(@TenantId)
		                    AND CONVERT(VARBINARY(128), TenantId) = CONVERT(VARBINARY(128), @TenantId)
		""";

		using var connection = CreateConnection();
		var rowsAffected = await ExecuteAsync(_ => connection.ExecuteAsync(
			string.Format(CultureInfo.InvariantCulture, sql, _schema, _tableName),
			new { MessageId = messageId, TenantId = CurrentTenantTerm }), cancellationToken).ConfigureAwait(false);

		if (rowsAffected > 0)
		{
			LogDeletedDeadLetterMessage(messageId);
		}

		return rowsAffected > 0;
	}

	/// <inheritdoc />
	public async Task<long> GetCountAsync(CancellationToken cancellationToken)
	{
		// An admin count is still tenant-scoped: an estate-wide total tells one tenant how many failures
		// every other tenant has, which is an inference channel even though no message body is returned.
		const string sql = """
            SELECT COUNT(*) FROM [{0}].[{1}]
            WHERE TenantId = @TenantId AND DATALENGTH(TenantId) = DATALENGTH(@TenantId)
              AND CONVERT(VARBINARY(128), TenantId) = CONVERT(VARBINARY(128), @TenantId)
            """;

		using var connection = CreateConnection();
		return await ExecuteAsync(_ => connection.ExecuteScalarAsync<long>(
			string.Format(CultureInfo.InvariantCulture, sql, _schema, _tableName),
			new { TenantId = CurrentTenantTerm }), cancellationToken).ConfigureAwait(false);
	}

	/// <inheritdoc />
	public async Task<int> CleanupOldMessagesAsync(int retentionDays, CancellationToken cancellationToken)
	{
		const string sql = """
		                    DELETE FROM [{0}].[{1}]
		                    WHERE MovedToDeadLetterAt < @CutoffDate AND TenantId = @TenantId AND DATALENGTH(TenantId) = DATALENGTH(@TenantId)
		                    AND CONVERT(VARBINARY(128), TenantId) = CONVERT(VARBINARY(128), @TenantId)
		""";

		using var connection = CreateConnection();
		var rowsAffected = await ExecuteAsync(_ => connection.ExecuteAsync(
			string.Format(CultureInfo.InvariantCulture, sql, _schema, _tableName),
			new { CutoffDate = DateTimeOffset.UtcNow.AddDays(-retentionDays), TenantId = CurrentTenantTerm }), cancellationToken)
			.ConfigureAwait(false);

		if (rowsAffected > 0)
		{
			LogCleanedUpOldDeadLetterMessages(rowsAffected, retentionDays);
		}

		return rowsAffected;
	}

	/// <summary>
	/// Executes one statement under the provider's transient-fault policy.
	/// </summary>
	/// <remarks>
	/// This store previously called Dapper directly, so a SQL Server deadlock victim (error 1205) reached
	/// the caller as an exception. A caller cannot distinguish that from a store outage and retries it,
	/// which for a store operation means the same dead letter written twice. The contract is won, lost or
	/// done -- never a deadlock. Classification lives in the policy, never here: this type must not grow
	/// a third copy of the transient-error set.
	/// <para>
	/// The connection is reused across attempts deliberately. SQL Server aborts the deadlocked
	/// TRANSACTION and leaves the connection usable, which is why the documented remedy is "rerun the
	/// transaction" rather than reconnect.
	/// </para>
	/// </remarks>
	/// <typeparam name="TResult">The statement's result type.</typeparam>
	/// <param name="statement">The statement to execute.</param>
	/// <param name="cancellationToken">A token to cancel the operation.</param>
	/// <returns>The statement's result.</returns>
	private Task<TResult> ExecuteAsync<TResult>(
		Func<CancellationToken, Task<TResult>> statement,
		CancellationToken cancellationToken) =>
		_retryPolicy.ExecuteAsync(statement, cancellationToken);

	/// <summary>
	/// Creates a new database connection.
	/// </summary>
	/// <returns>An open database connection.</returns>
	private IDbConnection CreateConnection()
	{
		var connection = new SqlConnection(_connectionString);
		connection.Open();
		return connection;
	}

	// Source-generated logging methods
	[LoggerMessage(DataSqlServerEventId.DeadLetterMessageStored, LogLevel.Information,
		"Stored dead letter message {MessageId} of type {MessageType} with reason {Reason}")]
	private partial void LogStoredDeadLetterMessage(string messageId, string messageType, string reason);

	[LoggerMessage(DataSqlServerEventId.DeadLetterStoreError, LogLevel.Information,
		"Marked dead letter message {MessageId} as replayed")]
	private partial void LogMarkedDeadLetterMessageAsReplayed(string messageId);

	[LoggerMessage(DataSqlServerEventId.DeadLetterRetrievalError, LogLevel.Information,
		"Deleted dead letter message {MessageId}")]
	private partial void LogDeletedDeadLetterMessage(string messageId);

	[LoggerMessage(DataSqlServerEventId.DeadLetterCleanupCompleted, LogLevel.Information,
		"Cleaned up {RowsAffected} old dead letter messages with retention of {RetentionDays} days")]
	private partial void LogCleanedUpOldDeadLetterMessages(int rowsAffected, int retentionDays);

	/// <summary>
	/// DTO for mapping database results.
	/// </summary>
	private sealed class DeadLetterMessageDto
	{
		public string Id { get; set; } = string.Empty;

		public string MessageId { get; set; } = string.Empty;

		public string MessageType { get; set; } = string.Empty;

		public string MessageBody { get; set; } = string.Empty;

		public string MessageMetadata { get; set; } = string.Empty;

		public string Reason { get; set; } = string.Empty;

		public string? ExceptionDetails { get; set; }

		public int ProcessingAttempts { get; set; }

		public DateTimeOffset MovedToDeadLetterAt { get; set; }

		public DateTimeOffset? FirstAttemptAt { get; set; }

		public DateTimeOffset? LastAttemptAt { get; set; }

		public bool IsReplayed { get; set; }

		public DateTimeOffset? ReplayedAt { get; set; }

		public string? SourceSystem { get; set; }

		public string? CorrelationId { get; set; }

		public string? Properties { get; set; }

		public DeadLetterMessage ToDeadLetterMessage() =>
			new()
			{
				Id = Id,
				MessageId = MessageId,
				MessageType = MessageType,
				MessageBody = MessageBody,
				MessageMetadata = MessageMetadata,
				Reason = Reason,
				ExceptionDetails = ExceptionDetails,
				ProcessingAttempts = ProcessingAttempts,
				MovedToDeadLetterAt = MovedToDeadLetterAt,
				FirstAttemptAt = FirstAttemptAt,
				LastAttemptAt = LastAttemptAt,
				IsReplayed = IsReplayed,
				ReplayedAt = ReplayedAt,
				SourceSystem = SourceSystem,
				CorrelationId = CorrelationId,
				Properties = string.IsNullOrWhiteSpace(Properties)
					? []
					: JsonSerializer.Deserialize(Properties, DeadLetterJsonContext.Default.DictionaryStringString) ?? [],
			};
	}

	/// <summary>The two counts a replay claim reports.</summary>
	/// <remarks>
	/// Two counts rather than one, because a zero claim count cannot tell an absent message from one that
	/// was already replayed, and the caller must do opposite things about them.
	/// </remarks>
	private sealed class ReplayClaimVerdict
	{
		/// <summary>One when this caller moved the message to replayed, zero when it did not.</summary>
		public long ClaimedCount { get; init; }

		/// <summary>One when the message exists in this tenant, zero when it does not.</summary>
		public long PresentCount { get; init; }

		/// <summary>Maps the counts onto the outcome, testing the claim first and by name.</summary>
		public DeadLetterReplayOutcome ToOutcome() =>
			ClaimedCount > 0 ? DeadLetterReplayOutcome.Claimed
			: PresentCount == 0 ? DeadLetterReplayOutcome.MessageNotFound
			: DeadLetterReplayOutcome.AlreadyReplayed;
	}
}
