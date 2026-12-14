// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0
using System.Data;
using System.Security.Cryptography;
using Excalibur.Dispatch;
using Microsoft.Data.SqlClient;

namespace Excalibur.Outbox.SqlServer;

public sealed partial class SqlServerOutboxStore
{
	private async Task CleanupExpiredPreparedSubmissionsAsync(SqlConnection connection, SqlTransaction transaction,
		int batchSize, CancellationToken cancellationToken)
	{
		var schema = _options.Tables.SchemaName;
		var receipts = _options.Tables.SubmissionReceiptsTableName;
		Excalibur.Data.Validation.SqlIdentifierValidator.ThrowIfInvalid(schema, nameof(schema));
		Excalibur.Data.Validation.SqlIdentifierValidator.ThrowIfInvalid(receipts, nameof(receipts));
		// The control row belongs to the receipt table itself: configuration aliases cannot
		// give cleanup a different expiry history from admission.
		var floor = await ReadPreparedClockAsync(connection, transaction, $"[{schema}].[{receipts}]",
			_options.Processing.CommandTimeoutSeconds, advance: true, DateTimeOffset.MinValue, cancellationToken).ConfigureAwait(false);
#pragma warning disable CA2100 // Schema and table identifiers are validated immediately above.
		await using var command = new SqlCommand($"DELETE TOP (@batch) FROM [{schema}].[{receipts}] WHERE RecordKind=1 AND DATALENGTH(OutboxTable)=DATALENGTH(@table) AND CONVERT(VARBINARY(522),OutboxTable)=CONVERT(VARBINARY(522),@table) AND AdmissionExpiresAt < @floor;", connection, transaction)
		{ CommandTimeout = _options.Processing.CommandTimeoutSeconds };
#pragma warning restore CA2100
		command.Parameters.Add("@batch", SqlDbType.Int).Value = batchSize;
		command.Parameters.Add("@floor", SqlDbType.DateTimeOffset).Value = floor;
		command.Parameters.Add("@table", SqlDbType.NVarChar, 261).Value = _options.Tables.QualifiedOutboxTableName;
		_ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
	}

	private static async Task<DateTimeOffset> ReadPreparedClockAsync(SqlConnection connection,
		SqlTransaction transaction, string receipts, int timeout, bool advance, DateTimeOffset minimum,
		CancellationToken cancellationToken)
	{
		// HOLDLOCK retains shared locks even with RCSI enabled. Only cleanup and terminal
		// expiry confirmations update the singleton; ordinary admissions can share its lock.
		var sql = advance ? $"""
			DECLARE @now DATETIMEOFFSET(7)=SYSUTCDATETIME();
			IF @minimum > @now SET @now=@minimum;
			UPDATE {receipts} WITH (UPDLOCK, HOLDLOCK)
			SET AdmissionExpiresAt=CASE WHEN AdmissionExpiresAt > @now THEN AdmissionExpiresAt ELSE @now END
			OUTPUT INSERTED.AdmissionExpiresAt
			WHERE RecordKind=0 AND ReceiptKey=CONVERT(BINARY(32),0x00);
			""" : $"""
			DECLARE @now DATETIMEOFFSET(7)=SYSUTCDATETIME();
			SELECT CASE WHEN AdmissionExpiresAt > @now THEN AdmissionExpiresAt ELSE @now END
			FROM {receipts} WITH (HOLDLOCK)
			WHERE RecordKind=0 AND ReceiptKey=CONVERT(BINARY(32),0x00);
			""";
#pragma warning disable CA2100 // The receipt identifier is validated by preparation or cleanup.
		await using var command = new SqlCommand(sql, connection, transaction) { CommandTimeout = timeout };
#pragma warning restore CA2100
		command.Parameters.Add("@minimum", SqlDbType.DateTimeOffset).Value = minimum;
		var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
		return value is DateTimeOffset floor ? floor
			: throw new InvalidOperationException("The prepared outbox expiry control row is missing. Restore its durable history; do not reseed it.");
	}

	private sealed class OrdinaryPreparation(SqlServerOutboxStore owner) : IOutboxPreparer
	{
		public ValueTask<IPreparedOutboxStage> PrepareMessageAsync(OutboundMessage message,
			DateTimeOffset admissionExpiresAt, CancellationToken cancellationToken)
		{
			ArgumentNullException.ThrowIfNull(message);
			cancellationToken.ThrowIfCancellationRequested();
			var schema = owner._options.Tables.SchemaName;
			var receipts = owner._options.Tables.SubmissionReceiptsTableName;
			Excalibur.Data.Validation.SqlIdentifierValidator.ThrowIfInvalid(schema, nameof(schema));
			Excalibur.Data.Validation.SqlIdentifierValidator.ThrowIfInvalid(receipts, nameof(receipts));
			var frozen = owner.FreezePreparedMessage(message);
			cancellationToken.ThrowIfCancellationRequested();
			return ValueTask.FromResult<IPreparedOutboxStage>(new PreparedOrdinaryStage(owner._connectionFactory,
				frozen, $"[{schema}].[{receipts}]", frozen.Table, frozen.Timeout, admissionExpiresAt.ToUniversalTime()));
		}
	}

	// Separate wrapper: transaction-only handles cannot be cast to this independent commit capability.
	private sealed class PreparedOrdinaryStage : IPreparedOutboxStage
	{
		private const int CanonicalVersion = 1;
		private readonly Func<SqlConnection> _connectionFactory;
		private readonly PreparedSqlWrite _write;
		private readonly string _receipts;
		private readonly string _table;
		private readonly int _timeout;
		private readonly byte[] _canonical;
		private readonly byte[] _digest;
		private readonly byte[] _key;

		internal PreparedOrdinaryStage(Func<SqlConnection> connectionFactory, PreparedSqlWrite write,
			string receipts, string table, int timeout, DateTimeOffset admissionExpiresAt)
		{
			_connectionFactory = connectionFactory;
			_write = write;
			_receipts = receipts;
			_table = table;
			_timeout = timeout;
			AdmissionExpiresAt = admissionExpiresAt;
			using var identity = new MemoryStream();
			using (var writer = new BinaryWriter(identity, System.Text.Encoding.UTF8, leaveOpen: true))
			{
				WriteText(writer, table);
				WriteText(writer, write.TenantId);
				WriteText(writer, write.MessageId);
			}
			_key = SHA256.HashData(identity.ToArray());
			using var canonical = new MemoryStream();
			using (var writer = new BinaryWriter(canonical, System.Text.Encoding.UTF8, leaveOpen: true))
			{
				WriteText(writer, "SqlServerOrdinaryOutbox/v1/SHA256");
				WriteText(writer, receipts);
				writer.Write(admissionExpiresAt.UtcTicks);
				var prepared = write.GetCanonicalWireBytes();
				writer.Write(prepared.Length);
				writer.Write(prepared);
			}
			_canonical = canonical.ToArray();
			_digest = SHA256.HashData(_canonical);
		}

		public string MessageId => _write.MessageId;
		public string? TenantId => _write.TenantId;
		public DateTimeOffset AdmissionExpiresAt { get; }
		public byte[] GetCanonicalWireBytes() => (byte[])_canonical.Clone();

		public async ValueTask<OutboxStageResult> StageAsync(CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested();
			SqlConnection? connection = null;
			SqlTransaction? transaction = null;
			try
			{
				connection = _connectionFactory();
				await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
				transaction = (SqlTransaction)await connection.BeginTransactionAsync(
					IsolationLevel.Serializable, cancellationToken).ConfigureAwait(false);
				_write.ValidateTransaction(transaction);
				var result = await StageOnTransactionAsync(connection, transaction, confirmExpiry: false, cancellationToken).ConfigureAwait(false);
				if (result != OutboxStageResult.AdmissionExpired) { return result; }
				// Release shared floor and receipt locks before taking the exclusive floor lock.
				// Upgrading in place can deadlock two simultaneous expiry refusals.
				await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
				await transaction.DisposeAsync().ConfigureAwait(false);
				transaction = (SqlTransaction)await connection.BeginTransactionAsync(
					IsolationLevel.Serializable, cancellationToken).ConfigureAwait(false);
				return await StageOnTransactionAsync(connection, transaction, confirmExpiry: true, cancellationToken).ConfigureAwait(false);
			}
			finally
			{
				// Teardown cannot revoke durable evidence, turn Unknown into failure, or replace
				// the original operation error. Always attempt both resource releases.
				try { if (transaction is not null) { await transaction.DisposeAsync().ConfigureAwait(false); } }
				catch (Exception) { }
				try { if (connection is not null) { await connection.DisposeAsync().ConfigureAwait(false); } }
				catch (Exception) { }
			}
		}

		private async ValueTask<OutboxStageResult> StageOnTransactionAsync(SqlConnection connection,
			SqlTransaction transaction, bool confirmExpiry, CancellationToken cancellationToken)
		{
			OutboxStageResult? established = null;
			var commitDispatched = false;
			try
			{
				// All operations acquire the floor before receipt and delivery locks.
				var now = await ReadPreparedClockAsync(connection, transaction, _receipts, _timeout,
					confirmExpiry, confirmExpiry ? AdmissionExpiresAt : DateTimeOffset.MinValue, cancellationToken).ConfigureAwait(false);
				// The key-range lock serializes first admission and retry reconciliation.
				await using (var lookup = Command(connection, transaction, $"""
					SELECT OutboxTable, MessageId, TenantId, CanonicalVersion, SubmissionDigest, AdmissionExpiresAt
					FROM {_receipts} WITH (UPDLOCK, HOLDLOCK) WHERE RecordKind=1 AND ReceiptKey=@key;
					"""))
				{
					lookup.Parameters.Add("@key", SqlDbType.Binary, 32).Value = (byte[])_key.Clone();
					await using var reader = await lookup.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
					if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
					{
						var matches = string.Equals(reader.GetString(0), _table, StringComparison.Ordinal)
							&& string.Equals(reader.GetString(1), MessageId, StringComparison.Ordinal)
							&& string.Equals(reader.GetString(2), TenantId, StringComparison.Ordinal)
							&& reader.GetInt32(3) == CanonicalVersion
							&& CryptographicOperations.FixedTimeEquals((byte[])reader.GetValue(4), _digest)
							&& reader.GetDateTimeOffset(5) == AdmissionExpiresAt;
						established = matches ? OutboxStageResult.AlreadyStaged : OutboxStageResult.Conflict;
						return established.Value;
					}
				}

				if (AdmissionExpiresAt <= now)
				{
					if (!confirmExpiry) { return OutboxStageResult.AdmissionExpired; }
					// A terminal refusal is durable only after the nondecreasing floor commits.
					commitDispatched = true;
					await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
					established = OutboxStageResult.AdmissionExpired;
					return established.Value;
				}

				// Reuse the transaction-owned insertion engine; no codec or transform runs during execution.
				await _write.StageAsync(transaction, cancellationToken).ConfigureAwait(false);
				await using (var receipt = Command(connection, transaction, $"""
					INSERT INTO {_receipts}
					(RecordKind,ReceiptKey,OutboxTable,MessageId,TenantId,CanonicalVersion,SubmissionDigest,AdmissionExpiresAt)
					VALUES (1,@key,@table,@id,@tenant,@version,@digest,@expires);
					"""))
				{
					receipt.Parameters.Add("@key", SqlDbType.Binary, 32).Value = (byte[])_key.Clone();
					receipt.Parameters.Add("@table", SqlDbType.NVarChar, 261).Value = _table;
					receipt.Parameters.Add("@id", SqlDbType.NVarChar, 255).Value = MessageId;
					receipt.Parameters.Add("@tenant", SqlDbType.NVarChar, 64).Value = TenantId!;
					receipt.Parameters.Add("@version", SqlDbType.Int).Value = CanonicalVersion;
					receipt.Parameters.Add("@digest", SqlDbType.Binary, 32).Value = (byte[])_digest.Clone();
					var expires = receipt.Parameters.Add("@expires", SqlDbType.DateTimeOffset);
					expires.Scale = 7;
					expires.Value = AdmissionExpiresAt;
					_ = await receipt.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
				}
				commitDispatched = true;
				await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
				established = OutboxStageResult.Staged;
				return established.Value;
			}
			catch (Exception) when (established.HasValue)
			{
				return established.Value;
			}
			catch (Exception) when (commitDispatched)
			{
				// A failed acknowledgement does not prove rollback. A later execution consults the witness.
				return OutboxStageResult.Unknown;
			}
			catch (Exception ex) when (TryGetDuplicateKeyViolation(ex, out _))
			{
				// KNOWN DEFECT, and this Unknown is the defect rather than a conservative choice. It is
				// permanent whenever the collision is durable: retention cleanup removes a receipt once its
				// admission deadline passes, whatever became of the message, while a row is removed only
				// once it is SENT -- so an unsent row outlives its own witness. Re-staging then lands here,
				// answers Unknown, and answers Unknown on every retry. A reconciler halts on a refusal by
				// design, so its checkpoint never advances past that event and every later event is behind
				// it. Single tenant, framework-minted id (the message id IS the event id), default
				// configuration. Nothing was committed when this is reached: the two catches above claim
				// the established and commit-dispatched cases first.
				//
				// THE RULED FIX IS ROLLBACK-AND-PROBE, and it is NOT implemented here:
				//   roll back and dispose, open a fresh Serializable transaction -- the pattern this file
				//   already uses above to upgrade the floor lock -- then SELECT TenantId WHERE Id = @id and
				//   answer from what was read: absent -> Unknown (the identity is free, so the next attempt
				//   inserts: transient, not a stall); this tenant -> Conflict, which a reconciler accepts as
				//   evidence the row is there; another tenant -> IdentityNotAvailable, terminal, and the
				//   reconciler must halt AND dead-letter or signal rather than retry.
				// The probe also makes the TryGetDuplicateKeyViolation conflation harmless on this path:
				// that predicate matches SQL Server's generic 2627/2601 without inspecting which constraint
				// fired, and a probe that finds no row at this id correctly answers Unknown.
				//
				// WHY IT IS NOT DONE HERE: Conflict is ACCEPTED by the reconciler, which then advances its
				// checkpoint. A probe that reports Conflict on evidence it did not really establish would
				// convert this liveness defect into a SAFETY one -- an obligation discharged that was never
				// fulfilled. Getting the rollback and the fresh transaction right needs a real server to
				// verify, and the equivalent fix IS implemented and RED-proven in the in-memory store, so
				// the two providers currently diverge. That divergence is recorded in the outbox
				// ARCHITECTURE.md rather than left for someone to discover.
				return OutboxStageResult.Unknown;
			}
		}

		private SqlCommand Command(SqlConnection connection, SqlTransaction transaction, string sql)
		{
			// SQL comes only from constant statements and identifiers validated during preparation.
#pragma warning disable CA2100
			return new SqlCommand(sql, connection, transaction) { CommandTimeout = _timeout };
#pragma warning restore CA2100
		}

		private static void WriteText(BinaryWriter writer, string? text)
		{
			writer.Write(text is not null);
			if (text is null) { return; }
			writer.Write(text.Length);
			foreach (var character in text) { writer.Write((ushort)character); }
		}
	}
}
