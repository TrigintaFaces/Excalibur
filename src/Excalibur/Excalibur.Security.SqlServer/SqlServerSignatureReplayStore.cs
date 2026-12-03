// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Data;
using System.Security.Cryptography;

using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;

namespace Excalibur.Security.SqlServer;

/// <summary>
/// A replay store shared by every instance connected to one SQL Server database.
/// </summary>
/// <remarks>
/// <para>
/// Each operation is one batch in one transaction. The row for a key is read under <c>UPDLOCK, HOLDLOCK</c>,
/// which also locks the key's absence, so of two callers claiming the same key one waits for the other and
/// sees its row. Every expiry is written and compared with <c>SYSUTCDATETIME()</c>, the server's clock, so no
/// application clock decides when a claim lapses.
/// </para>
/// <para>
/// A committed write is durable before it is acknowledged, so a record survives a restart or a failover of a
/// synchronously replicated database. That is the difference from the Redis store.
/// </para>
/// </remarks>
internal sealed class SqlServerSignatureReplayStore : ISignatureReplayStore
{
	// Outcome codes returned by the batches, matching SignatureReplayOutcome.
	private const string ClaimBatch = """
		SET XACT_ABORT ON;
		BEGIN TRANSACTION;
		DECLARE @now DATETIME2(7) = SYSUTCDATETIME(), @consumed BIT, @expires DATETIME2(7), @outcome INT;
		SELECT @consumed = consumed, @expires = expires_at FROM {0} WITH (UPDLOCK, HOLDLOCK) WHERE replay_key = @key;
		IF @@ROWCOUNT = 0
		BEGIN
			INSERT INTO {0} (replay_key, token, consumed, expires_at)
			VALUES (@key, @token, 0, DATEADD(MILLISECOND, @ms % 1000, DATEADD(SECOND, @ms / 1000, @now)));
			SET @outcome = 0;
		END
		ELSE IF @expires <= @now
		BEGIN
			UPDATE {0} SET token = @token, consumed = 0,
				expires_at = DATEADD(MILLISECOND, @ms % 1000, DATEADD(SECOND, @ms / 1000, @now))
			WHERE replay_key = @key;
			SET @outcome = 0;
		END
		ELSE
			SET @outcome = CASE WHEN @consumed = 1 THEN 2 ELSE 1 END;
		IF @prune = 1
			DELETE TOP (500) FROM {0} WHERE expires_at < DATEADD(MINUTE, -1, @now) AND replay_key <> @key;
		COMMIT TRANSACTION;
		SELECT @outcome;
		""";

	// Success is recorded without the claim, unless the key is already consumed and live; returns 1 when the
	// write replaced another caller's live claim.
	private const string CompleteBatch = """
		SET XACT_ABORT ON;
		BEGIN TRANSACTION;
		DECLARE @now DATETIME2(7) = SYSUTCDATETIME(), @held NVARCHAR(64), @consumed BIT, @expires DATETIME2(7);
		SELECT @held = token, @consumed = consumed, @expires = expires_at FROM {0} WITH (UPDLOCK, HOLDLOCK) WHERE replay_key = @key;
		IF @@ROWCOUNT = 0
			INSERT INTO {0} (replay_key, token, consumed, expires_at)
			VALUES (@key, @token, 1, DATEADD(MILLISECOND, @ms % 1000, DATEADD(SECOND, @ms / 1000, @now)));
		ELSE IF NOT (@consumed = 1 AND @expires > @now)
			UPDATE {0} SET token = @token, consumed = 1,
				expires_at = DATEADD(MILLISECOND, @ms % 1000, DATEADD(SECOND, @ms / 1000, @now))
			WHERE replay_key = @key;
		COMMIT TRANSACTION;
		SELECT CASE WHEN @consumed = 0 AND @expires > @now AND @held <> @token THEN 1 ELSE 0 END;
		""";

	// Removes the row only while it is still the caller's own claim.
	private const string ReleaseBatch = """
		DELETE FROM {0} WHERE replay_key = @key AND token = @token AND consumed = 0;
		SELECT @@ROWCOUNT;
		""";

	private const int MaxKeyLength = 128;
	private const int MaxAttempts = 5;

	private readonly string _connectionString;
	private readonly int _commandTimeout;
	private readonly string _claim;
	private readonly string _complete;
	private readonly string _release;
	private int _claims;

	public SqlServerSignatureReplayStore(IOptions<SqlServerSignatureReplayStoreOptions> options)
	{
		ArgumentNullException.ThrowIfNull(options);
		var value = options.Value;
		_connectionString = value.ConnectionString;
		_commandTimeout = value.CommandTimeoutSeconds;
		var table = $"[{value.SchemaName}].[{value.TableName}]";
		_claim = ClaimBatch.Replace("{0}", table, StringComparison.Ordinal);
		_complete = CompleteBatch.Replace("{0}", table, StringComparison.Ordinal);
		_release = ReleaseBatch.Replace("{0}", table, StringComparison.Ordinal);
	}

	public async ValueTask<SignatureReplayClaim> TryClaimAsync(string key, TimeSpan lease, CancellationToken cancellationToken)
	{
		var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));

		// Expired rows of keys never seen again are pruned a few at a time, on one claim in 256.
		var prune = (Interlocked.Increment(ref _claims) & 0xFF) == 0;
		var outcome = await ExecuteAsync(_claim, key, token, lease, prune, cancellationToken).ConfigureAwait(false);
		return outcome switch
		{
			0 => new SignatureReplayClaim(SignatureReplayOutcome.Claimed, token),
			2 => new SignatureReplayClaim(SignatureReplayOutcome.Consumed, Token: null),
			_ => new SignatureReplayClaim(SignatureReplayOutcome.InFlight, Token: null),
		};
	}

	public async ValueTask<bool> CompleteAsync(string key, string claimToken, TimeSpan retainFor, CancellationToken cancellationToken) =>
		await ExecuteAsync(_complete, key, claimToken, retainFor, prune: false, cancellationToken).ConfigureAwait(false) == 1;

	public async ValueTask<bool> ReleaseAsync(string key, string claimToken, CancellationToken cancellationToken) =>
		await ExecuteAsync(_release, key, claimToken, TimeSpan.Zero, prune: false, cancellationToken).ConfigureAwait(false) == 1;

	private async ValueTask<int> ExecuteAsync(
		string batch, string key, string token, TimeSpan duration, bool prune, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrEmpty(key);
		ArgumentException.ThrowIfNullOrEmpty(token);
		if (key.Length > MaxKeyLength)
		{
			throw new ArgumentException($"A replay key is at most {MaxKeyLength} characters.", nameof(key));
		}

		for (var attempt = 1; ; attempt++)
		{
			try
			{
				var connection = new SqlConnection(_connectionString);
				await using (connection.ConfigureAwait(false))
				{
					await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
					var command = connection.CreateCommand();
					await using (command.ConfigureAwait(false))
					{
#pragma warning disable CA2100 // The only composed text is the table name, validated as a plain identifier at startup.
						command.CommandText = batch;
#pragma warning restore CA2100
						command.CommandTimeout = _commandTimeout;
						command.Parameters.Add(new SqlParameter("@key", SqlDbType.NVarChar, MaxKeyLength) { Value = key });
						command.Parameters.Add(new SqlParameter("@token", SqlDbType.NVarChar, 64) { Value = token });
						command.Parameters.Add(new SqlParameter("@ms", SqlDbType.BigInt)
						{
							Value = Math.Max(1L, (long)Math.Ceiling(duration.TotalMilliseconds)),
						});
						command.Parameters.Add(new SqlParameter("@prune", SqlDbType.Bit) { Value = prune });
						return Convert.ToInt32(
							await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
							System.Globalization.CultureInfo.InvariantCulture);
					}
				}
			}
			catch (SqlException ex) when (attempt < MaxAttempts && IsTransientConflict(ex))
			{
				// Two first claims of one key can deadlock converting their range locks, or race an insert; the
				// batch rolled back whole, so running it again sees the winner's row.
			}
		}
	}

	private static bool IsTransientConflict(SqlException exception) =>
		exception.Number is 1205 or 2627 or 2601;
}
