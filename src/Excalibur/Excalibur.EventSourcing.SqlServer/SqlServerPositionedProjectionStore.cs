// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Data;

using System.Diagnostics.CodeAnalysis;
using System.Text.Json;

using Dapper;

using Excalibur.Dispatch;

using Microsoft.Data.SqlClient;

namespace Excalibur.EventSourcing.SqlServer;

/// <summary>
/// The positioned half of the SQL Server projection store: reads state and position as one
/// observation, and writes them as one indivisible action.
/// </summary>
/// <typeparam name="TProjection">The projection type.</typeparam>
/// <remarks>
/// <para>
/// <b>Why a MERGE and not an UPDATE.</b> The write has to express three outcomes against one row —
/// matched and advancing, matched and refused, and absent — and it must do so atomically with the state
/// write. <c>UPDLOCK, HOLDLOCK</c> is what makes the match-or-insert decision serializable against a
/// concurrent writer; without it two callers can both take the NOT MATCHED branch.
/// </para>
/// <para>
/// <b>The insert arm is guarded, and the guard is the whole point.</b> An unguarded
/// <c>WHEN NOT MATCHED THEN INSERT</c> fires when the caller supplied a NON-NULL expected position and
/// the row is absent — which happens when the projection was deleted between the caller's read and its
/// write. The store would then report success for a write whose precondition ("the stored position is
/// 12") was false, silently RECREATING a projection that erasure had removed. Guarding on
/// <c>@ExpectedPosition IS NULL</c> makes that case fall through to no action, which is reported as
/// <see cref="ProjectionAdvanceOutcome.Vanished"/>.
/// </para>
/// <para>
/// <b>Why <c>OUTPUT $action</c> rather than the row count.</b> A MERGE reports one affected row for an
/// update and one for an insert, and zero for both "matched but the condition failed" and "no row at
/// all" — so the row count cannot separate the outcomes the contract must distinguish. <c>$action</c>
/// names which branch fired, and its absence distinguishes the two zero cases when read together with
/// the position the same statement returns.
/// </para>
/// <para>
/// <b>This type does not serialize.</b> It receives the read-model JSON already encoded and returns it
/// still encoded, so the projection's wire shape is decided in exactly ONE place per provider -- the
/// owning store, which sources the canonical read-model options. A second serializer here would be a
/// second chance to write a document the canonical read path cannot load back, which is a defect class
/// this framework has already paid for once.
/// </para>
/// </remarks>
internal sealed class SqlServerPositionedProjectionStore<TProjection>
	where TProjection : class
{
	private readonly Func<SqlConnection> _connectionFactory;
	private readonly string _tableName;

	// Takes the ALREADY-QUALIFIED "[schema].[table]" rather than a bare name, so there is exactly one
	// place that decides how the table is addressed and this store cannot drift from the one that
	// created it.
	internal SqlServerPositionedProjectionStore(
		Func<SqlConnection> connectionFactory,
		string qualifiedTable)
	{
		_connectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
		_tableName = qualifiedTable ?? throw new ArgumentNullException(nameof(qualifiedTable));
	}

	/// <summary>Reads the state and the position in one statement.</summary>
	[RequiresUnreferencedCode("Projection deserialization is reflective.")]
	[RequiresDynamicCode("Projection deserialization is reflective.")]
	internal async Task<(string? Data, ProjectionPosition Position)> GetWithPositionAsync(
		string id,
		string tenantId,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(id);

		// ONE statement, deliberately. Two reads admit a writer between them, after which the position
		// the caller holds certifies a prefix its state does not contain -- and the conditional write
		// then ACCEPTS, losing every event in the gap.
#pragma warning disable CA2100 // Table name is a validated configured identifier, bracketed below
		var sql =
			$"SELECT Data, LastAppliedPosition FROM {_tableName} WHERE Id = @Id AND TenantId = @TenantId AND DATALENGTH(TenantId) = DATALENGTH(@TenantId) AND CONVERT(VARBINARY(128), TenantId) = CONVERT(VARBINARY(128), @TenantId);";
#pragma warning restore CA2100

		await using var connection = _connectionFactory();
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		var row = await connection.QuerySingleOrDefaultAsync<PositionedRow>(
			new CommandDefinition(sql, new { Id = id, TenantId = tenantId }, cancellationToken: cancellationToken))
			.ConfigureAwait(false);

		if (row is null || row.Data is null)
		{
			// A row that does not exist is not a fold over any prefix, so UNPLACEABLE is the true
			// reading rather than a convenient one. Unnumbered would assert a complete fold over state
			// that does not exist.
			return (null, ProjectionPosition.Unplaceable);
		}

		// The stored value decodes to one of THREE states, and only the positioned one can be advanced
		// from: the two that carry no number are refused by the write below and repaired by a rebuild.
		// The decoding lives in ProjectionPosition so every provider agrees on it; a provider that
		// compared against its own sentinel here would be a silent cross-provider divergence no
		// single-provider test could see.
		var position = ProjectionPosition.FromStored(row.LastAppliedPosition);

		return (position.Kind == ProjectionPositionKind.Retired ? null : row.Data, position);
	}

	/// <summary>Writes the state and the position together, conditionally.</summary>
	[RequiresUnreferencedCode("Projection serialization is reflective.")]
	[RequiresDynamicCode("Projection serialization is reflective.")]
	internal async Task<ProjectionAdvanceResult> UpsertAtPositionAsync(
		string id,
		string data,
		long? expectedPosition,
		long newPosition,
		string tenantId,
		long? fencingToken,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(id);
		ArgumentOutOfRangeException.ThrowIfNegative(newPosition);
		ArgumentNullException.ThrowIfNull(data);

		// A NEGATIVE EXPECTATION IS THE ADOPT LICENCE THROUGH A DIFFERENT DOOR. The negatives are the
		// sentinel space for the two states that carry no number, so a caller naming one as "the position I
		// read" would be matching a row this store refuses by design. ExpectedPositionOrNull is the only
		// legal source for this argument and never yields a negative.
		if (expectedPosition is { } claimed)
		{
			ArgumentOutOfRangeException.ThrowIfNegative(claimed, nameof(expectedPosition));
		}

		// The UPDATE arm carries BOTH conjuncts of the contract:
		//   target.LastAppliedPosition = @ExpectedPosition  -- orders concurrent writers
		//   @NewPosition > target.LastAppliedPosition       -- orders this writer against its own past
		// The second is not redundant. A caller obtains its expected position by READING it, so on a
		// redelivery the first conjunct is satisfied by construction; only the forward-only rule refuses
		// the re-application.
		//
		// IT ALSO REQUIRES A NON-NULL EXPECTATION, and that is the arm that used to adopt. The comparison
		// was `= COALESCE(@ExpectedPosition, -1)`, which mapped "I read no position" onto the unnumbered
		// sentinel and so MATCHED an existing numberless row, stamping this batch's position onto a state
		// whose prefix nobody established. A caller that read nothing may only INSERT; the NOT MATCHED arm
		// below is where that happens, and a numberless row is refused instead.
#pragma warning disable CA2100 // Table name is a validated configured identifier, bracketed below
		var sql = $"""
			DECLARE @Result TABLE (Act NVARCHAR(10));

			MERGE {_tableName} WITH (UPDLOCK, HOLDLOCK) AS target
			USING (SELECT @Id AS Id, @TenantId AS TenantId) AS source
			ON target.Id = source.Id AND target.TenantId = source.TenantId AND DATALENGTH(target.TenantId) = DATALENGTH(source.TenantId) AND CONVERT(VARBINARY(128), target.TenantId) = CONVERT(VARBINARY(128), source.TenantId)
			WHEN MATCHED
				AND @ExpectedPosition IS NOT NULL
				AND target.LastAppliedPosition = @ExpectedPosition
				AND @NewPosition > target.LastAppliedPosition THEN
				UPDATE SET Data = @Data, UpdatedAt = @UpdatedAt, LastAppliedPosition = @NewPosition
			WHEN NOT MATCHED AND @ExpectedPosition IS NULL THEN
				INSERT (Id, Data, CreatedAt, UpdatedAt, TenantId, LastAppliedPosition)
				VALUES (@Id, @Data, @UpdatedAt, @UpdatedAt, @TenantId, @NewPosition)
			OUTPUT $action INTO @Result;

			SELECT
				(SELECT TOP 1 Act FROM @Result) AS Act,
				(SELECT LastAppliedPosition FROM {_tableName}
				 WHERE Id = @Id AND TenantId = @TenantId AND DATALENGTH(TenantId) = DATALENGTH(@TenantId) AND CONVERT(VARBINARY(128), TenantId) = CONVERT(VARBINARY(128), @TenantId)) AS CurrentPosition;
			""";

		// A REBUILD'S WRITE is the same statement inside a transaction that first takes the fence row under the
		// update/range lock a clear takes, so a clear cannot commit between the comparison and the write. The live
		// path passes no token and runs the statement above unchanged.
		if (fencingToken is not null)
		{
			sql = $"""
				SET XACT_ABORT ON;
				BEGIN TRANSACTION;
				DECLARE @Recorded BIGINT;
				SELECT @Recorded = TRY_CONVERT(BIGINT, JSON_VALUE(Data, '$.fence'))
				FROM {_tableName} WITH (UPDLOCK, HOLDLOCK)
				WHERE Id = @FenceId AND {TenantPredicate};
				IF @Recorded IS NULL OR @Token < @Recorded
				BEGIN
					ROLLBACK TRANSACTION;
					SELECT CAST('FENCED' AS NVARCHAR(10)) AS Act, CAST(NULL AS BIGINT) AS CurrentPosition;
					RETURN;
				END;
				{sql}
				COMMIT TRANSACTION;
				""";
		}
#pragma warning restore CA2100

		var parameters = new DynamicParameters();
		parameters.Add("@Id", id);
		parameters.Add("@Data", data);
		parameters.Add("@UpdatedAt", DateTimeOffset.UtcNow);
		parameters.Add("@TenantId", tenantId);
		// DbType is pinned, not inferred. A nullable long arrives at the ADO boundary as a boxed null
		// that carries no type, and what happens next is up to the ENGINE: PostgreSQL refuses to plan
		// the statement at all (42P08), while SQL Server silently recovers it from an adjacent literal.
		// One root cause, two outcomes, and the next provider gets whichever its engine gives -- so the
		// type is stated here rather than left to be rediscovered per provider.
		parameters.Add("@ExpectedPosition", expectedPosition, DbType.Int64);
		parameters.Add("@NewPosition", newPosition, DbType.Int64);
		if (fencingToken is not null)
		{
			parameters.Add("@FenceId", RebuildFenceId);
			parameters.Add("@Token", fencingToken, DbType.Int64);
		}

		await using var connection = _connectionFactory();
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		var outcome = await connection.QuerySingleAsync<MergeOutcomeRow>(
			new CommandDefinition(sql, parameters, cancellationToken: cancellationToken)).ConfigureAwait(false);

		if (outcome.Act == "FENCED")
		{
			return new ProjectionAdvanceResult(ProjectionAdvanceOutcome.Fenced, null);
		}

		if (outcome.Act is not null)
		{
			return new ProjectionAdvanceResult(ProjectionAdvanceOutcome.Applied, newPosition);
		}

		// No branch fired. Two different worlds, and the caller must not treat them alike: a row that is
		// still there refused the condition, and a row that is gone was deleted -- which is how erasure
		// removes personal data. Recreating it would reinstate erased data from the event stream.
		if (outcome.CurrentPosition is not { } current)
		{
			return new ProjectionAdvanceResult(ProjectionAdvanceOutcome.Vanished, null);
		}

		// Terminal, not a supersede: there is no number to advance from, and re-reading yields the
		// same value and the same refusal, so Superseded here is an unbounded redelivery loop. That is the
		// arm a careless edit reintroduces, and a numberless row landing in it retries forever.
		//
		// BOTH no-number states report the SAME outcome, deliberately. This result describes what the WRITE
		// did; it carries no state, and the position was read at a different instant from the one the write
		// was refused at, so an outcome characterising the stored STATE would attribute a property of the
		// row-at-read-time to a write refused earlier. A caller that needs to know what the row holds reads
		// its position, where ProjectionPositionKind reports it as a measured fact.
		if (current == ProjectionPosition.RetiredSentinel)
		{
			return new ProjectionAdvanceResult(ProjectionAdvanceOutcome.Vanished, null);
		}

		var held = ProjectionPosition.FromStored(current);
		return held.Kind == ProjectionPositionKind.Positioned
			? new ProjectionAdvanceResult(ProjectionAdvanceOutcome.Superseded, held.Value)
			: new ProjectionAdvanceResult(ProjectionAdvanceOutcome.Unplaceable, null);
	}

	/// <summary>
	/// Writes a state that is a complete fold over a prefix carrying no global position number.
	/// </summary>
	/// <remarks>
	/// One statement, and the position is written rather than left to a default. A row created here is
	/// NOT adoptable -- a positioned write refuses every row carrying no number -- but it reads back as a
	/// COMPLETE FOLD whose coordinate is unknown rather than as a state related to no prefix at all, and
	/// that is the whole difference between this and the blind upsert. Writing the sentinel explicitly
	/// also means a row created by this method and a row created before positions existed decode
	/// identically, which is correct -- both hold a complete fold.
	/// </remarks>
	internal async Task UpsertUnnumberedAsync(
		string id,
		string data,
		string tenantId,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(id);
		ArgumentNullException.ThrowIfNull(data);

#pragma warning disable CA2100 // Table name is a validated configured identifier, bracketed below
		var sql = $"""
			MERGE {_tableName} WITH (UPDLOCK, HOLDLOCK) AS target
			USING (SELECT @Id AS Id, @TenantId AS TenantId) AS source
			ON target.Id = source.Id AND target.TenantId = source.TenantId AND DATALENGTH(target.TenantId) = DATALENGTH(source.TenantId) AND CONVERT(VARBINARY(128), target.TenantId) = CONVERT(VARBINARY(128), source.TenantId)
			WHEN MATCHED AND (target.LastAppliedPosition IS NULL OR target.LastAppliedPosition <> @Retired) THEN
				UPDATE SET Data = @Data, UpdatedAt = @UpdatedAt, LastAppliedPosition = @Unnumbered
			WHEN NOT MATCHED THEN
				INSERT (Id, Data, CreatedAt, UpdatedAt, TenantId, LastAppliedPosition)
				VALUES (@Id, @Data, @UpdatedAt, @UpdatedAt, @TenantId, @Unnumbered);
			""";
#pragma warning restore CA2100

		var parameters = new DynamicParameters();
		parameters.Add("@Id", id);
		parameters.Add("@Data", data);
		parameters.Add("@UpdatedAt", DateTimeOffset.UtcNow);
		parameters.Add("@TenantId", tenantId);
		parameters.Add("@Unnumbered", ProjectionPosition.Unnumbered.ToStored());
		parameters.Add("@Retired", ProjectionPosition.RetiredSentinel);

		await using var connection = _connectionFactory();
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
		var affected = await connection.ExecuteAsync(
			new CommandDefinition(sql, parameters, cancellationToken: cancellationToken)).ConfigureAwait(false);
		if (affected == 0)
		{
			throw new InvalidOperationException("This projection key is retired. Use a new projection generation to rebuild it.");
		}
	}

	/// <summary>
	/// Overwrites an existing row's state and position, for a caller that folded the whole stream.
	/// </summary>
	/// <remarks>
	/// <para>
	/// A plain UPDATE, where the advancing write is a MERGE. Unconditional on POSITION -- a state folded
	/// from an empty seed has no prior prefix for a condition to be written against -- but conditional on
	/// the row EXISTING, which is a different question and the one this statement still asks.
	/// </para>
	/// <para>
	/// <b>There is no not-matched arm, and that is the point.</b> An absent row means the projection was
	/// deleted, deletion is how erasure removes personal data, and a whole-stream replay is precisely
	/// the write that could reconstruct it. A plain UPDATE cannot insert, so creating is inexpressible
	/// here rather than merely avoided, and <c>@@ROWCOUNT</c> is what reports the absence.
	/// </para>
	/// </remarks>
	internal async Task<ProjectionRebuildResult> RebuildAtPositionAsync(
		string id,
		string data,
		long newPosition,
		string tenantId,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(id);
		ArgumentOutOfRangeException.ThrowIfNegative(newPosition);
		ArgumentNullException.ThrowIfNull(data);

#pragma warning disable CA2100 // Table name is a validated configured identifier, bracketed below
		var sql = $"""
			UPDATE {_tableName} WITH (UPDLOCK, HOLDLOCK)
			SET Data = @Data, UpdatedAt = @UpdatedAt, LastAppliedPosition = @NewPosition
			WHERE Id = @Id AND TenantId = @TenantId AND DATALENGTH(TenantId) = DATALENGTH(@TenantId) AND CONVERT(VARBINARY(128), TenantId) = CONVERT(VARBINARY(128), @TenantId)
			  AND (LastAppliedPosition IS NULL OR LastAppliedPosition <> @Retired);
			""";
#pragma warning restore CA2100

		var parameters = new DynamicParameters();
		parameters.Add("@Id", id);
		parameters.Add("@Data", data);
		parameters.Add("@UpdatedAt", DateTimeOffset.UtcNow);
		parameters.Add("@TenantId", tenantId);
		parameters.Add("@NewPosition", ProjectionPosition.At(newPosition).ToStored());
		parameters.Add("@Retired", ProjectionPosition.RetiredSentinel);

		await using var connection = _connectionFactory();
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		// The rows the statement changed IS the existence answer, taken from the write itself. A separate
		// SELECT would be a second observation, and the row can be deleted between the two.
		var affected = await connection.ExecuteAsync(
			new CommandDefinition(sql, parameters, cancellationToken: cancellationToken)).ConfigureAwait(false);

		return new ProjectionRebuildResult(
			affected > 0 ? ProjectionRebuildOutcome.Applied : ProjectionRebuildOutcome.Vanished);
	}

	/// <summary>The reserved key of the per-partition rebuild fence, held as a retired row.</summary>
	internal const string RebuildFenceId = "_excalibur_rebuild_fence";

	private const string TenantPredicate = "TenantId = @TenantId AND DATALENGTH(TenantId) = DATALENGTH(@TenantId) AND CONVERT(VARBINARY(128), TenantId) = CONVERT(VARBINARY(128), @TenantId)";

	/// <summary>Removes every live row in one tenant partition, keeping retirement markers, behind the rebuild fence.</summary>
	/// <remarks>
	/// One transaction. The fence row is read under an update/range lock, a lower token is refused before
	/// anything is deleted, and the accepted token is recorded before the commit, so a stale clear can never
	/// delete rows written after a newer clear. The fence is a retired row, so reads, queries and counts skip it
	/// and the delete keeps it.
	/// </remarks>
	internal async Task<bool> ClearAsync(string tenantId, long? fencingToken, CancellationToken cancellationToken)
	{
		const string Tenant = TenantPredicate;
#pragma warning disable CA2100 // Table name is a validated configured identifier, bracketed below
		var sql = $"""
			SET XACT_ABORT ON;
			BEGIN TRANSACTION;
			DECLARE @Recorded BIGINT;
			SELECT @Recorded = TRY_CONVERT(BIGINT, JSON_VALUE(Data, '$.fence'))
			FROM {_tableName} WITH (UPDLOCK, HOLDLOCK)
			WHERE Id = @FenceId AND {Tenant};
			IF @Token IS NOT NULL AND @Recorded IS NOT NULL AND @Token < @Recorded
			BEGIN
				ROLLBACK TRANSACTION;
				SELECT CAST(0 AS BIT);
				RETURN;
			END;
			DELETE FROM {_tableName}
			WHERE {Tenant} AND (LastAppliedPosition IS NULL OR LastAppliedPosition <> @Retired);
			IF @Token IS NOT NULL
			BEGIN
				MERGE {_tableName} WITH (UPDLOCK, HOLDLOCK) AS target
				USING (SELECT @FenceId AS Id, @TenantId AS TenantId) AS source
				ON target.Id = source.Id AND target.TenantId = source.TenantId AND DATALENGTH(target.TenantId) = DATALENGTH(source.TenantId) AND CONVERT(VARBINARY(128), target.TenantId) = CONVERT(VARBINARY(128), source.TenantId)
				WHEN MATCHED THEN
					UPDATE SET Data = @FenceData, UpdatedAt = @Now, LastAppliedPosition = @Retired
				WHEN NOT MATCHED THEN
					INSERT (Id, Data, CreatedAt, UpdatedAt, TenantId, LastAppliedPosition)
					VALUES (@FenceId, @FenceData, @Now, @Now, @TenantId, @Retired);
			END;
			COMMIT TRANSACTION;
			SELECT CAST(1 AS BIT);
			""";
#pragma warning restore CA2100

		await using var connection = _connectionFactory();
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
		return await connection.QuerySingleAsync<bool>(new CommandDefinition(
			sql,
			new
			{
				TenantId = tenantId,
				Retired = ProjectionPosition.RetiredSentinel,
				FenceId = RebuildFenceId,
				Token = fencingToken,
				FenceData = fencingToken is { } token ? "{\"fence\":" + token.ToString(System.Globalization.CultureInfo.InvariantCulture) + "}" : null,
				Now = DateTimeOffset.UtcNow,
			},
			cancellationToken: cancellationToken)).ConfigureAwait(false);
	}

	/// <summary>Reads the token this tenant partition's fence records.</summary>
	internal async Task<long?> GetRebuildFenceAsync(string tenantId, CancellationToken cancellationToken)
	{
#pragma warning disable CA2100 // Table name is a validated configured identifier, bracketed below
		var sql = $"SELECT TRY_CONVERT(BIGINT, JSON_VALUE(Data, '$.fence')) FROM {_tableName} WHERE Id = @FenceId AND {TenantPredicate}";
#pragma warning restore CA2100
		await using var connection = _connectionFactory();
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
		return await connection.QuerySingleOrDefaultAsync<long?>(new CommandDefinition(sql,
			new { FenceId = RebuildFenceId, TenantId = tenantId }, cancellationToken: cancellationToken)).ConfigureAwait(false);
	}

	private sealed record PositionedRow(string? Data, long? LastAppliedPosition);

	/// <summary>
	/// Rewrites the state at the position the row already holds, without moving the position.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <b>Why this is not the MERGE above with a relaxed comparison.</b> That statement requires
	/// <c>@NewPosition &gt; target.LastAppliedPosition</c>, and relaxing it to <c>&gt;=</c> does not
	/// produce this operation — it produces a general non-advancing write, which is exactly what the
	/// advancing path exists to refuse when a batch is redelivered. This statement matches the
	/// position and does not write it.
	/// </para>
	/// <para>
	/// <b>It cannot INSERT, and that is the point.</b> An absent row means the projection was deleted,
	/// deletion is how erasure removes personal data, and a re-fold that recreated it would reinstate
	/// what the erasure removed. A plain UPDATE has no not-matched arm, so creating is not expressible
	/// here rather than merely avoided.
	/// </para>
	/// <para>
	/// The <c>-1</c> sentinel is a row that carries no established position. It cannot match a real
	/// position, so it falls through to <c>RequiresRebuild</c> rather than to <c>Superseded</c>: the
	/// caller cannot fix it by re-reading, because there is nothing to re-read toward.
	/// </para>
	/// </remarks>
	[RequiresUnreferencedCode("Projection serialization is reflective.")]
	[RequiresDynamicCode("Projection serialization is reflective.")]
	internal async Task<ProjectionRefoldResult> RefoldAtPositionAsync(
		string id,
		string data,
		long atPosition,
		string tenantId,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(id);
		ArgumentOutOfRangeException.ThrowIfNegative(atPosition);
		ArgumentNullException.ThrowIfNull(data);

#pragma warning disable CA2100 // Table name is a validated configured identifier, bracketed below
		var sql = $"""
			UPDATE {_tableName} WITH (UPDLOCK, HOLDLOCK)
			SET Data = @Data, UpdatedAt = @UpdatedAt
			WHERE Id = @Id AND TenantId = @TenantId AND DATALENGTH(TenantId) = DATALENGTH(@TenantId) AND CONVERT(VARBINARY(128), TenantId) = CONVERT(VARBINARY(128), @TenantId) AND LastAppliedPosition = @AtPosition;

			SELECT
				@@ROWCOUNT AS Affected,
				(SELECT LastAppliedPosition FROM {_tableName}
				 WHERE Id = @Id AND TenantId = @TenantId AND DATALENGTH(TenantId) = DATALENGTH(@TenantId) AND CONVERT(VARBINARY(128), TenantId) = CONVERT(VARBINARY(128), @TenantId)) AS CurrentPosition;
			""";
#pragma warning restore CA2100

		var parameters = new DynamicParameters();
		parameters.Add("@Id", id);
		parameters.Add("@Data", data);
		parameters.Add("@UpdatedAt", DateTimeOffset.UtcNow);
		parameters.Add("@TenantId", tenantId);
		parameters.Add("@AtPosition", atPosition, DbType.Int64);

		await using var connection = _connectionFactory();
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		var outcome = await connection.QuerySingleAsync<RefoldOutcomeRow>(
			new CommandDefinition(sql, parameters, cancellationToken: cancellationToken)).ConfigureAwait(false);

		return ClassifyRefold(outcome.Affected, outcome.CurrentPosition, atPosition);
	}

	/// <summary>
	/// Turns a re-fold's row count and the position the row holds into an outcome.
	/// </summary>
	/// <remarks>
	/// Shared shape across every provider, written once here and mirrored in each because their
	/// transports differ but the four cases do not:
	/// <list type="bullet">
	/// <item>the update landed — <c>Applied</c>, and the position is unchanged by construction</item>
	/// <item>no row at all — <c>Vanished</c>. Never recreate; deletion is how erasure works</item>
	/// <item>a row carrying no established position — <c>RequiresRebuild</c>, terminal</item>
	/// <item>a row at a different real position — <c>Superseded</c></item>
	/// </list>
	/// </remarks>
	internal static ProjectionRefoldResult ClassifyRefold(int affected, long? currentPosition, long atPosition)
	{
		if (affected > 0)
		{
			return new ProjectionRefoldResult(ProjectionRefoldOutcome.Applied, atPosition);
		}

		if (currentPosition is not { } current)
		{
			return new ProjectionRefoldResult(ProjectionRefoldOutcome.Vanished, null);
		}

		if (current == ProjectionPosition.RetiredSentinel)
		{
			return new ProjectionRefoldResult(ProjectionRefoldOutcome.Vanished, null);
		}

		return current < 0
			? new ProjectionRefoldResult(ProjectionRefoldOutcome.RequiresRebuild, null)
			: new ProjectionRefoldResult(ProjectionRefoldOutcome.Superseded, current);
	}

	private sealed record RefoldOutcomeRow(int Affected, long? CurrentPosition);

	private sealed record MergeOutcomeRow(string? Act, long? CurrentPosition);
}
