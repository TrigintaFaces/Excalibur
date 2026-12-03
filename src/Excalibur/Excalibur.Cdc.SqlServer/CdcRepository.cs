// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using System.Data;
using System.Data.Common;
using System.Globalization;

using Excalibur.Data.Validation;

namespace Excalibur.Cdc.SqlServer;

/// <summary>
/// Provides methods for interacting with SQL Server Change Data Capture (CDC) tables.
/// </summary>
public class CdcRepository : ICdcRepository, ICdcRepositoryLsnMapping
{
	private readonly IDbConnection _connection;
	private readonly int _commandTimeoutSeconds;

	/// <summary>
	/// Initializes a new instance of the <see cref="CdcRepository" /> class using a provided database connection.
	/// </summary>
	/// <param name="connection"> The database connection to use for CDC queries. </param>
	/// <param name="commandTimeoutSeconds">
	/// The command timeout in seconds for database operations.
	/// Defaults to <see cref="DbTimeouts.RegularTimeoutSeconds"/> (60s).
	/// </param>
	/// <exception cref="ArgumentNullException"> Thrown if <paramref name="connection" /> is null. </exception>
	public CdcRepository(IDbConnection connection, int commandTimeoutSeconds = DbTimeouts.RegularTimeoutSeconds)
	{
		ArgumentNullException.ThrowIfNull(connection);

		_connection = connection;
		_commandTimeoutSeconds = commandTimeoutSeconds;
	}

	/// <summary>
	/// Initializes a new instance of the <see cref="CdcRepository" /> class using a database wrapper.
	/// </summary>
	/// <param name="db"> The database wrapper providing the connection. </param>
	/// <exception cref="ArgumentNullException"> Thrown if <paramref name="db" /> is null. </exception>
	public CdcRepository(IDb db)
	{
		ArgumentNullException.ThrowIfNull(db);

		_connection = db.Connection;
		_commandTimeoutSeconds = DbTimeouts.RegularTimeoutSeconds;
	}

	/// <inheritdoc />
	public async Task<byte[]> GetNextLsnAsync(byte[] lastProcessedLsn, CancellationToken cancellationToken)
	{
		const string CommandText = "SELECT sys.fn_cdc_increment_lsn(@LastProcessedLsn);";

		using var command = CreateCommand(CommandText, cancellationToken);
		AddParameter(command, "LastProcessedLsn", lastProcessedLsn, DbType.Binary, 10);

		return (byte[])(await ReadScalarRowAsync(command, required: true, single: true, cancellationToken).ConfigureAwait(false))!;
	}

	/// <inheritdoc />
	public async Task<byte[]?> GetNextLsnAsync(string captureInstance, byte[] lastProcessedLsn, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(captureInstance);
		ArgumentNullException.ThrowIfNull(lastProcessedLsn);
		var normalizedCaptureInstance = NormalizeCaptureInstanceForSql(captureInstance);
		SqlIdentifierValidator.ThrowIfInvalid(normalizedCaptureInstance, nameof(captureInstance));

		var commandText = $"""
		                   SELECT Top 1 __$start_lsn AS Next_LSN
		                   FROM cdc.{normalizedCaptureInstance}_CT
		                   WHERE __$start_lsn > @LastProcessedLsn
		                   ORDER BY __$start_lsn;
		                   """;

		using var command = CreateCommand(commandText, cancellationToken);
		AddParameter(command, "LastProcessedLsn", lastProcessedLsn, DbType.Binary, 10);

		return (byte[]?)await ReadScalarRowAsync(command, required: false, single: true, cancellationToken).ConfigureAwait(false);
	}

	/// <inheritdoc />
	public async Task<DateTime?> GetLsnToTimeAsync(byte[] lsn, CancellationToken cancellationToken)
	{
		const string CommandText = "SELECT CAST(sys.fn_cdc_map_lsn_to_time(@Lsn) AS DATETIME2(3)) AS LSN_TIME;";

		using var command = CreateCommand(CommandText, cancellationToken);
		AddParameter(command, "Lsn", lsn, DbType.Binary, 10);

		return (DateTime?)await ReadScalarRowAsync(command, required: false, single: true, cancellationToken).ConfigureAwait(false);
	}

	/// <inheritdoc />
	public async Task<byte[]?> GetTimeToLsnAsync(DateTime lsnDate, string relationalOperator, CancellationToken cancellationToken)
	{
		const string CommandText = "SELECT sys.fn_cdc_map_time_to_lsn(@RelationalOperator, @LsnDate);";

		using var command = CreateCommand(CommandText, cancellationToken);
		AddParameter(command, "LsnDate", lsnDate, null);
		AddParameter(command, "RelationalOperator", relationalOperator, DbType.String);

		return (byte[]?)await ReadScalarRowAsync(command, required: true, single: true, cancellationToken).ConfigureAwait(false);
	}

	/// <inheritdoc />
	public async Task<byte[]> GetMinPositionAsync(string captureInstance, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(captureInstance);
		var normalizedCaptureInstance = NormalizeCaptureInstanceForSql(captureInstance);
		SqlIdentifierValidator.ThrowIfInvalid(normalizedCaptureInstance, nameof(captureInstance));

		const string CommandText = "SELECT sys.fn_cdc_get_min_lsn(@CaptureInstance);";

		using var command = CreateCommand(CommandText, cancellationToken);
		AddParameter(command, "CaptureInstance", normalizedCaptureInstance, DbType.String);

		return (byte[])(await ReadScalarRowAsync(command, required: true, single: true, cancellationToken).ConfigureAwait(false))!;
	}

	/// <inheritdoc />
	public async Task<byte[]> GetMaxPositionAsync(CancellationToken cancellationToken)
	{
		const string CommandText = "SELECT sys.fn_cdc_get_max_lsn();";

		using var command = CreateCommand(CommandText, cancellationToken);

		return (byte[])(await ReadScalarRowAsync(command, required: true, single: true, cancellationToken).ConfigureAwait(false))!;
	}

	/// <inheritdoc />
	public async Task<bool> ChangesExistAsync(
		byte[] fromPosition,
		byte[] toPosition,
		IEnumerable<string> captureInstances,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(captureInstances);

		foreach (var captureInstance in captureInstances)
		{
			var normalizedCaptureInstance = NormalizeCaptureInstanceForSql(captureInstance);
			SqlIdentifierValidator.ThrowIfInvalid(normalizedCaptureInstance, nameof(captureInstances));

			// Query the CT table directly instead of fn_cdc_get_all_changes TVF.
			// The TVF materializes ALL rows in [fromLsn, toLsn] before TOP/WHERE filtering,
			// causing SQL timeouts on high-volume tables. The CT table has an index on
			// __$start_lsn, so this existence check uses an index seek — fast and predictable.
			var commandText = $"""
			                   SELECT TOP 1 1
			                   FROM cdc.{normalizedCaptureInstance}_CT
			                   WHERE __$start_lsn >= @from_lsn AND __$start_lsn <= @to_lsn
			                   """;

		using var command = CreateCommand(commandText, cancellationToken);
		AddParameter(command, "from_lsn", fromPosition, DbType.Binary, 10);
		AddParameter(command, "to_lsn", toPosition, DbType.Binary, 10);

			object? exists;
			try
			{
				exists = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
			}
			catch (Exception ex) when (CdcCancellationTranslation.IsCancellationInDisguise(ex, cancellationToken))
			{
				// This query runs BEFORE the row fetch on every poll, so a shutdown is at least as likely to
				// land here as there.
				throw CdcCancellationTranslation.AsCancellation(ex, cancellationToken);
			}

			if (exists is not null and not DBNull && Convert.ToInt32(exists, CultureInfo.InvariantCulture) > 0)
			{
				return true;
			}
		}

		return false;
	}

	/// <inheritdoc />
	public async Task<byte[]?> GetNextValidLsnAsync(byte[] lastProcessedLsn, CancellationToken cancellationToken)
	{
		const string CommandText = """
		                           SELECT TOP 1 tran_begin_lsn
		                           FROM cdc.lsn_time_mapping
		                           WHERE tran_begin_lsn > @lastProcessedLsn
		                           AND tran_begin_time IS NOT NULL
		                           ORDER BY tran_begin_lsn ASC;
		                           """;

		using var command = CreateCommand(CommandText, cancellationToken);
		AddParameter(command, "lastProcessedLsn", lastProcessedLsn, DbType.Binary, 10);

		return (byte[]?)await ReadScalarRowAsync(command, required: false, single: false, cancellationToken).ConfigureAwait(false);
	}

	/// <inheritdoc />
	/// <remarks>
	/// <para>
	/// <b>A CANCELLED FETCH SURFACES <see cref="OperationCanceledException"/>, AND THAT TRANSLATION
	/// HAPPENS HERE RATHER THAN FURTHER OUT.</b> Cancelling the token while a change-fetch is in flight
	/// does not raise a cancellation from the client: SqlClient raises a SqlException reading "A severe
	/// error occurred on the current command", measured against a real Agent-enabled server. Three
	/// handlers in the processor and the Postgres sibling all catch OperationCanceledException behind an
	/// IsCancellationRequested guard so a cancelled batch logs a quiet stop -- on this path none of them
	/// could fire, and the consumer got a severe SQL error rethrown out of a graceful shutdown.
	/// </para>
	/// <para>
	/// <b>THE PLACEMENT IS THE FIX, not the exception type.</b> The resilience pipeline wraps the layer
	/// ABOVE this one, so translating at the processor boundary would leave the exception travelling the
	/// whole retry and circuit-breaker chain as a provider fault and change only what the consumer sees.
	/// Translating inside the innermost layer resilience wraps is what keeps a shutdown out of that chain.
	/// </para>
	/// <para>
	/// It does NOT touch the resilience predicates, deliberately. The transient allowlist is an allowlist
	/// of error numbers with a false default, and the cancellation SqlException carries Number = 0 -- so
	/// this exception was never retried and never counted toward the breaker, before or after. An
	/// unrecognised error number reading as NOT transient is the correct shape and is left alone.
	/// </para>
	/// </remarks>
	public async Task<IEnumerable<CdcRow>> FetchChangesAsync(
		string captureInstance,
		int batchSize,
		byte[] fromLsn,
		byte[] toLsn,
		byte[]? lastSequenceValue,
		CdcOperationCodes lastOperation,
		CancellationToken cancellationToken,
		string? logicalTableName = null)
	{
		try
		{
			return await FetchChangesCoreAsync(
				captureInstance,
				batchSize,
				fromLsn,
				toLsn,
				lastSequenceValue,
				lastOperation,
				cancellationToken,
				logicalTableName).ConfigureAwait(false);
		}
		catch (Exception ex) when (CdcCancellationTranslation.IsCancellationInDisguise(ex, cancellationToken))
		{
			throw CdcCancellationTranslation.AsCancellation(ex, cancellationToken);
		}
	}

	/// <inheritdoc />
	[System.Diagnostics.CodeAnalysis.SuppressMessage(
		"Maintainability",
		"CA1506:Avoid excessive class coupling",
		Justification = "CDC query method requires many Dapper/ADO.NET/CDC types; coupling is inherent to the domain.")]
	private async Task<IEnumerable<CdcRow>> FetchChangesCoreAsync(
		string captureInstance,
		int batchSize,
		byte[] fromLsn,
		byte[] toLsn,
		byte[]? lastSequenceValue,
		CdcOperationCodes lastOperation,
		CancellationToken cancellationToken,
		string? logicalTableName = null)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(captureInstance);
		ArgumentNullException.ThrowIfNull(fromLsn);
		ArgumentNullException.ThrowIfNull(toLsn);
		var normalizedCaptureInstance = NormalizeCaptureInstanceForSql(captureInstance);
		SqlIdentifierValidator.ThrowIfInvalid(normalizedCaptureInstance, nameof(captureInstance));

		// Callers typically pass fromLsn == toLsn (point query) to bound the TVF scan to a
		// single LSN. The method supports range queries (fromLsn < toLsn) but callers must
		// be aware that fn_cdc_get_all_changes materializes ALL rows in [fromLsn, toLsn]
		// before TOP/WHERE filtering — wide ranges cause timeouts on high-volume tables.
		// Pagination within a single LSN uses (seqval, operation) ordering.
		var commandText = $"""
		                   SELECT TOP (@batchSize)
		                   	'{captureInstance}' AS TableName,
		                   	sys.fn_cdc_map_lsn_to_time(__$start_lsn) AS CommitTime,
		                   	__$start_lsn AS Position,
		                   	__$seqval AS SequenceValue,
		                   	__$operation AS OperationCode,
		                   *
		                   FROM cdc.fn_cdc_get_all_changes_{normalizedCaptureInstance}(@fromLsn, @toLsn, N'all update old')
		                   WHERE
		                   (
		                   @lastSequenceValue IS NULL
		                   OR
		                   (
		                   		__$start_lsn > @fromLsn
		                   		OR
		                   		(
		                   			__$start_lsn = @fromLsn
		                   			AND
		                   			(
		                   				(@lastOperation = 3 AND __$seqval = @lastSequenceValue AND __$operation = 4)
		                   				OR
		                   				(__$seqval > @lastSequenceValue)
		                   			)
		                   		)
		                   )
		                   )
		                   ORDER BY
		                   __$start_lsn,
		                   __$seqval,
		                   __$operation
		                   """;

		using var command = CreateCommand(commandText, cancellationToken);
		AddParameter(command, "@batchSize", batchSize, DbType.Int32);
		AddParameter(command, "fromLsn", fromLsn, DbType.Binary, 10);
		AddParameter(command, "toLsn", toLsn, DbType.Binary, 10);
		AddParameter(command, "lastSequenceValue", lastSequenceValue, DbType.Binary);
		AddParameter(command, "@lastOperation", (int)lastOperation, DbType.Int32);
		var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		var resultList = new List<CdcRow>();

		await using (reader.ConfigureAwait(false))
		{
			// Pre-compute the column ordinals and filter once for all rows.
			// This avoids per-row LINQ filtering and repeated string comparisons.
			var userColumnNames = new List<string>();
			var userColumnOrdinals = new List<int>();
			var sharedDataTypes = new Dictionary<string, Type>(StringComparer.Ordinal);

			for (var i = 0; i < reader.FieldCount; i++)
			{
				var columnName = reader.GetName(i);

				// Skip CDC metadata columns and our synthetic projection columns
				if (columnName.StartsWith("__$", StringComparison.OrdinalIgnoreCase) ||
					string.Equals(columnName, "TableName", StringComparison.OrdinalIgnoreCase) ||
					string.Equals(columnName, "CommitTime", StringComparison.OrdinalIgnoreCase) ||
					string.Equals(columnName, "OperationCode", StringComparison.OrdinalIgnoreCase) ||
					string.Equals(columnName, "SequenceValue", StringComparison.OrdinalIgnoreCase))
				{
					continue;
				}

				userColumnNames.Add(columnName);
				userColumnOrdinals.Add(i);
				var fieldType = reader.GetFieldType(i);
				if (fieldType is not null)
				{
					sharedDataTypes[columnName] = fieldType;
				}
			}

			while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			{
				cancellationToken.ThrowIfCancellationRequested();

				var changes = new Dictionary<string, object>(userColumnNames.Count, StringComparer.Ordinal);
				for (var i = 0; i < userColumnNames.Count; i++)
				{
					changes[userColumnNames[i]] = reader.GetValue(userColumnOrdinals[i]);
				}

				var cdcRow = new CdcRow
				{
					TableName = (string)reader["TableName"],
					OperationCode = GetOperationCode(Convert.ToInt32(reader["OperationCode"], CultureInfo.CurrentCulture)),
					Lsn = (byte[])reader["Position"],
					SeqVal = (byte[])reader["SequenceValue"],
					CommitTime = (DateTime)reader["CommitTime"],
					Changes = changes,
					// Share the pre-computed DataTypes dictionary across all rows in this batch.
					// The schema is identical for every row in the same result set.
					DataTypes = sharedDataTypes,
				};

				resultList.Add(cdcRow);
			}
		}

		return resultList;
	}

	/// <summary>
	/// Asynchronously releases the unmanaged resources used by the <see cref="CdcRepository" />.
	/// </summary>
	/// <returns> A value task that represents the asynchronous dispose operation. </returns>
	public async ValueTask DisposeAsync()
	{
		await DisposeCoreAsync().ConfigureAwait(false);
		GC.SuppressFinalize(this);
	}

	/// <summary>
	/// Releases all resources used by the <see cref="CdcRepository" />.
	/// </summary>
	public void Dispose()
	{
		Dispose(disposing: true);
		GC.SuppressFinalize(this);
	}

	/// <summary>
	/// Core asynchronous disposal implementation.
	/// </summary>
	/// <returns> A value task that represents the asynchronous disposal operation. </returns>
	protected virtual async ValueTask DisposeCoreAsync() => await CdcDisposalHelper.SafeDisposeAsync(_connection).ConfigureAwait(false);

	/// <summary>
	/// Core disposal implementation.
	/// </summary>
	/// <param name="disposing"> True if disposing managed resources; otherwise, false. </param>
	protected virtual void Dispose(bool disposing)
	{
		if (disposing)
		{
			_connection.Dispose();
		}
	}

	[System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities",
		Justification = "Private callers supply fixed SQL templates; interpolated capture identifiers pass SqlIdentifierValidator, and all data values are bound parameters.")]
	private DbCommand CreateCommand(string text, CancellationToken cancellationToken)
	{
		cancellationToken.ThrowIfCancellationRequested();
		var candidate = _connection.Ready().CreateCommand();
		if (candidate is not DbCommand command)
		{
			candidate.Dispose();
			throw new InvalidOperationException("CDC requires an asynchronous DbCommand.");
		}
		try
		{
			command.CommandText = text;
			command.CommandType = CommandType.Text;
			command.CommandTimeout = _commandTimeoutSeconds;
			return command;
		}
		catch
		{
			command.Dispose();
			throw;
		}
	}

	private static void AddParameter(DbCommand command, string name, object? value, DbType? type, int? size = null)
	{
		var parameter = command.CreateParameter();
		parameter.ParameterName = name;
		if (type.HasValue && (type != DbType.String || value is not null))
		{
			parameter.DbType = type.Value;
		}
		parameter.Direction = ParameterDirection.Input;
		parameter.Value = value ?? DBNull.Value;
		if (size.HasValue)
		{
			parameter.Size = size.Value;
		}
		else if (value is string { Length: <= 4000 })
		{
			parameter.Size = 4000;
		}
		_ = command.Parameters.Add(parameter);
	}

	// Every scalar query the repository runs goes through here, so this is where a cancelled one is
	// translated. Translating only the row fetch left the queries that run before it on each poll raising a
	// provider fault on shutdown, which was then retried and counted toward the circuit breaker.
	private static async Task<object?> ReadScalarRowAsync(
		DbCommand command, bool required, bool single, CancellationToken cancellationToken)
	{
		try
		{
			return await ReadScalarRowCoreAsync(command, required, single, cancellationToken).ConfigureAwait(false);
		}
		catch (Exception ex) when (CdcCancellationTranslation.IsCancellationInDisguise(ex, cancellationToken))
		{
			throw CdcCancellationTranslation.AsCancellation(ex, cancellationToken);
		}
	}

	private static async Task<object?> ReadScalarRowCoreAsync(
		DbCommand command, bool required, bool single, CancellationToken cancellationToken)
	{
		await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
		object? value = null;
		if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
		{
			var cell = reader.GetValue(0);
			value = cell is DBNull ? null : cell;
			if (single && await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			{
				throw new InvalidOperationException("Sequence contains more than one element");
			}
			while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) { }
		}
		else if (required)
		{
			throw new InvalidOperationException("Sequence contains no elements");
		}
		// Match the prior row-query path: surface errors and cancellation in later results.
		while (await reader.NextResultAsync(cancellationToken).ConfigureAwait(false)) { }
		return value;
	}

	private static CdcOperationCodes GetOperationCode(int operationCode) =>
		operationCode switch
		{
			1 => CdcOperationCodes.Delete,
			2 => CdcOperationCodes.Insert,
			3 => CdcOperationCodes.UpdateBefore,
			4 => CdcOperationCodes.UpdateAfter,
			_ => CdcOperationCodes.Unknown,
		};

	/// <summary>
	/// Normalizes a user-provided table/capture identifier into SQL Server CDC capture-instance format.
	/// </summary>
	/// <param name="captureInstance">A capture instance (for example, <c>dbo_Orders</c>) or dotted table name (for example, <c>dbo.Orders</c>).</param>
	/// <returns>
	/// The original value when no normalization applies, or a normalized capture instance (<c>schema_table</c>)
	/// for valid two-part dotted names.
	/// </returns>
	private static string NormalizeCaptureInstanceForSql(string captureInstance)
	{
		if (captureInstance.IndexOf('.', StringComparison.Ordinal) < 0)
		{
			return captureInstance;
		}

		var parts = captureInstance.Split('.', StringSplitOptions.None);
		if (parts.Length != 2)
		{
			return captureInstance;
		}

		if (parts.Any(static part => string.IsNullOrWhiteSpace(part) || !SqlIdentifierValidator.IsValid(part)))
		{
			return captureInstance;
		}

		return string.Concat(parts[0], "_", parts[1]);
	}
}
