// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;


using Excalibur.Dispatch;

using Microsoft.Data.Sqlite;

namespace Excalibur.EventSourcing.Sqlite;

/// <summary>
/// Creates event sourcing tables on first use, tracked per physical (database, table) pair and per
/// logical role so a second store with a different table name, database file, or purpose still creates
/// its own table. Thread-safe via <see cref="SemaphoreSlim"/>.
/// </summary>
internal static class SqliteTableInitializer
{
	private static readonly SemaphoreSlim InitLock = new(1, 1);

	// Keyed by (connection string, table name, role) so initialization is tracked per physical table
	// AND per logical purpose, not once per process. Rationale for each component:
	//  * connection string - distinguishes database files and named shared-cache in-memory DBs (the
	//    same table name in two files must each be created).
	//  * table name - distinguishes tables within one file.
	//  * role - distinguishes the events table from the snapshots table so a consumer that legitimately
	//    configures the SAME table name for both does not have one initialization slot clobber the other
	//    (events and snapshots have different DDL; a single shared slot would create only the first and
	//    leave the second uninitialized, then fail with "no such table" at runtime).
	// A ValueTuple key is used instead of a delimiter-joined string: string joining is ambiguous because
	// a SQLite connection string can itself contain the delimiter (e.g. "Data Source=..."), so distinct
	// inputs could collide into one key. Structural tuple equality (ordinal for each string component)
	// makes the composition unambiguous.
	private static readonly ConcurrentDictionary<(string ConnectionString, string Table, string Role), bool> Initialized =
		new();

	private const string EventsRole = "events";
	private const string SnapshotsRole = "snapshots";
	private const string CheckpointsRole = "checkpoints";

	// The reserved key for rows that belong to no tenant, read from its single canonical declaration.
	// Deliberately NOT a const: a const is inlined at compile time, which would reintroduce a second
	// spelling of the untenanted partition here the moment the canonical value changed.
	private static readonly string UntenantedTenantId = TenantScope.UntenantedSentinel;

	internal static async Task EnsureEventsTableAsync(
		SqliteConnection connection,
		string table,
		bool requireTenant,
		CancellationToken cancellationToken)
	{
		var key = BuildKey(connection, table, EventsRole);
		if (Initialized.ContainsKey(key))
		{
			return;
		}

		await InitLock.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			if (Initialized.ContainsKey(key))
			{
				return;
			}

			await SqliteCommands.ExecuteAsync(connection, EventsTableDdl(table, ifNotExists: true), cancellationToken: cancellationToken)
				.ConfigureAwait(false);

			// The counter the store allocates positions from. Created alongside the events table because a
			// store that has one without the other cannot append at all.
			await SqliteCommands.ExecuteAsync(connection, PositionTableDdl(table), cancellationToken: cancellationToken)
				.ConfigureAwait(false);

			// An existing table is NOT touched by CREATE TABLE IF NOT EXISTS, so a database created by an
			// earlier version keeps whatever shape it had while this store emits SQL for the current one.
			// Reconcile it before declaring the table initialized -- same two-stage shape as the snapshots
			// table below: bring an untenanted table onto the current schema, then converge legacy rows.
			await ReconcileEventsTableAsync(connection, table, cancellationToken).ConfigureAwait(false);
			await ConvergeUntenantedEventsToDefaultTenantAsync(connection, table, requireTenant, cancellationToken)
				.ConfigureAwait(false);

            await EnsureAppendWitnessSchemaAsync(connection, table, cancellationToken).ConfigureAwait(false);

			Initialized[key] = true;
		}
		finally
		{
			InitLock.Release();
		}
	}

    private static async Task EnsureAppendWitnessSchemaAsync(SqliteConnection connection, string table, CancellationToken token)
    {
#pragma warning disable CA1849 // SQLite exposes its nondeferred writer reservation through the synchronous overload.
        await using var transaction = connection.BeginTransaction(deferred: false);
#pragma warning restore CA1849
        var columns = (await SqliteCommands.QueryAsync(connection, static row => row.GetString(0),
            "SELECT name FROM pragma_table_info(@Table);", [("Table", table)], transaction,
            cancellationToken: token).ConfigureAwait(false)).ToHashSet(StringComparer.Ordinal);
        foreach (var name in new[] { "BatchFirstPosition", "BatchEventCount", "AppendKind" })
        {
            if (!columns.Contains(name))
            {
                await SqliteCommands.ExecuteAsync(connection,
                    $"ALTER TABLE [{table}] ADD COLUMN [{name}] INTEGER;", transaction: transaction,
                    cancellationToken: token).ConfigureAwait(false);
            }
        }
        // Existing duplicates fail admission. Do not delete rows or invent ownership to create this key.
        await SqliteCommands.ExecuteAsync(connection,
            $"CREATE UNIQUE INDEX IF NOT EXISTS [IX_{table}_EventIdentity] ON [{table}] (TenantId, EventId);",
            transaction: transaction, cancellationToken: token).ConfigureAwait(false);
        await transaction.CommitAsync(token).ConfigureAwait(false);
    }

	internal static async Task EnsureSnapshotsTableAsync(
		SqliteConnection connection,
		string table,
		bool requireTenant,
		CancellationToken cancellationToken)
	{
		var key = BuildKey(connection, table, SnapshotsRole);
		if (Initialized.ContainsKey(key))
		{
			return;
		}

		await InitLock.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			if (Initialized.ContainsKey(key))
			{
				return;
			}

			await SqliteCommands.ExecuteAsync(connection, SnapshotsTableDdl(table, ifNotExists: true), cancellationToken: cancellationToken)
				.ConfigureAwait(false);

			// An existing table is NOT touched by CREATE TABLE IF NOT EXISTS, so a database created by an
			// earlier version keeps whatever shape it had while this store emits SQL for the current one.
			// Reconcile it before declaring the table initialized.
			await ReconcileSnapshotsTableAsync(connection, table, cancellationToken).ConfigureAwait(false);
			await ConvergeUntenantedRowsToDefaultTenantAsync(connection, table, requireTenant, cancellationToken)
				.ConfigureAwait(false);

			Initialized[key] = true;
		}
		finally
		{
			InitLock.Release();
		}
	}

	/// <summary>
	/// Creates the subscription checkpoint table on first use.
	/// </summary>
	/// <remarks>
	/// Every other store in this package creates its own table on first use, and a checkpoint store that
	/// did not would be the one SQLite store a consumer had to provision by hand -- failing with "no such
	/// table" on a path where every sibling simply works. There is no reconcile stage: creation is
	/// create-if-absent and nothing here alters an existing table. The companion definitions table
	/// changed shape once, to one row per projection, and is not migrated -- see the declaration on
	/// <see cref="CheckpointsTableDdl(string)"/>.
	/// </remarks>
	internal static async Task EnsureCheckpointsTableAsync(
		SqliteConnection connection,
		string table,
		CancellationToken cancellationToken)
	{
		var key = BuildKey(connection, table, CheckpointsRole);
		if (Initialized.ContainsKey(key))
		{
			return;
		}

		await InitLock.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			if (Initialized.ContainsKey(key))
			{
				return;
			}

			await SqliteCommands.ExecuteAsync(connection, CheckpointsTableDdl(table), cancellationToken: cancellationToken)
				.ConfigureAwait(false);

			Initialized[key] = true;
		}
		finally
		{
			InitLock.Release();
		}
	}

	/// <summary>
	/// The current subscription checkpoint schema. Mirrors
	/// <c>Scripts/002_CreateSubscriptionCheckpointSchema.sql</c> -- the two are required to stay identical.
	/// </summary>
	/// <remarks>
	/// BINARY collation is load-bearing, not cosmetic: the advance is a compare-and-set keyed on the
	/// subscription name, and under a case-insensitive collation two subscriptions differing only in case
	/// would share one checkpoint and each would skip whatever the other had consumed.
	/// </remarks>
	internal static string CheckpointsTableDdl(string table) =>
		// ddl-migration: replacement-and-replay {table}Readers docs=docs-site/docs/migration/checkpoint-schema-upgrade.md test=tests/integration/Excalibur.Integration.Tests/EventSourcing/Sqlite/SqliteSubscriptionCheckpointStoreConformanceShould.cs#ReplaceLegacyCheckpointTablesWithoutChangingLegacyRows - Provision the new reader companion with the replacement roster; never reuse legacy routing state.
		// ddl-migration: replacement-and-replay {table} docs=docs-site/docs/migration/checkpoint-schema-upgrade.md test=tests/integration/Excalibur.Integration.Tests/EventSourcing/Sqlite/SqliteSubscriptionCheckpointStoreConformanceShould.cs#ReplaceLegacyCheckpointTablesWithoutChangingLegacyRows - Choose a fresh checkpoint name and fresh destinations; existing legacy tables are not converted.
		// ddl-migration: retained-legacy {table}Definitions docs=docs-site/docs/migration/checkpoint-schema-upgrade.md test=tests/integration/Excalibur.Integration.Tests/EventSourcing/Sqlite/SqliteSubscriptionCheckpointStoreConformanceShould.cs#ReplaceLegacyCheckpointTablesWithoutChangingLegacyRows - Retain old definitions unchanged; the current store never reads them.
		$"""
		CREATE TABLE IF NOT EXISTS [{table}] (
		    SubscriptionName TEXT NOT NULL COLLATE BINARY,
		    ProjectionKey TEXT NOT NULL COLLATE BINARY,
		    DefinitionHash TEXT NOT NULL COLLATE BINARY CHECK (length(DefinitionHash) = 64 AND DefinitionHash NOT GLOB '*[^0-9A-F]*'),
		    Destination TEXT NOT NULL COLLATE BINARY,
		    DestinationScope TEXT NULL COLLATE BINARY,
		    BindingId TEXT NOT NULL COLLATE BINARY UNIQUE,
		    Position INTEGER NULL CHECK (Position IS NULL OR Position >= 0),
		    PRIMARY KEY (SubscriptionName, ProjectionKey)
		);
		CREATE TABLE IF NOT EXISTS [{table}Readers] (
		    SubscriptionName TEXT NOT NULL COLLATE BINARY,
		    ReaderName TEXT NOT NULL COLLATE BINARY,
		    Revision TEXT NOT NULL COLLATE BINARY,
		    BindingId TEXT NOT NULL COLLATE BINARY REFERENCES [{table}](BindingId),
		    PRIMARY KEY (SubscriptionName, ReaderName)
		);
		""";

	// Distinguishes physical tables AND logical roles: the same table name in two different database
	// files (or two distinctly-named in-memory DBs) yields two distinct keys, so each is created; and
	// the same table name used for both events and snapshots yields two distinct keys (different role),
	// so both are initialized. The tuple key avoids the delimiter-ambiguity of a joined string (a
	// connection string can itself contain any chosen delimiter).
	private static (string ConnectionString, string Table, string Role) BuildKey(
		SqliteConnection connection,
		string table,
		string role)
		=> (connection.ConnectionString, table, role);

	/// <summary>
	/// The position counter that orders this store's global stream.
	/// </summary>
	/// <remarks>
	/// Named after the events table it orders, so two event stores in one database get one counter each
	/// rather than silently sharing a position space. The CHECK makes a second counter row
	/// unrepresentable rather than merely discouraged: two counters would reintroduce gaps.
	/// </remarks>
	internal static string PositionTableDdl(string table) =>
		$"""
		CREATE TABLE IF NOT EXISTS [{table}_Position] (
			Id INTEGER PRIMARY KEY CHECK (Id = 1),
			Value INTEGER NOT NULL
		);
		-- Seeded from the table's own high-water mark, not from 0. GlobalPosition is the rowid and is
		-- the PRIMARY KEY, so a counter seeded at 0 against a database that already holds events would
		-- allocate a position that already exists and every append would fail on the key.
		INSERT OR IGNORE INTO [{table}_Position] (Id, Value)
		SELECT 1, COALESCE((SELECT MAX(GlobalPosition) FROM [{table}]), 0);
		""";

	/// <summary>
	/// The current events schema. Single source for both the create path and the rebuild path so the two
	/// cannot drift: a rebuild that reproduced the schema separately would silently diverge from the table
	/// new databases get. Mirrors <c>Scripts/001_CreateEventStoreSchema.sql</c> -- the two are required to
	/// stay identical (see that file's header).
	/// </summary>
	private static string EventsTableDdl(string table, bool ifNotExists) =>
		$"""
		CREATE TABLE {(ifNotExists ? "IF NOT EXISTS " : string.Empty)}[{table}] (
			-- Deliberately NOT AUTOINCREMENT. The store assigns this value from the position counter
			-- table inside the appending transaction so that an aborted append burns no position and the
			-- committed stream is always a contiguous prefix. SQLite serializes writers, so it cannot
			-- commit two appends out of position order the way a server engine can -- but an aborted
			-- append would still leave a hole, and a subscriber cannot tell a hole it must wait for from
			-- one it must skip. Allocating here removes the distinction rather than documenting it.
			GlobalPosition INTEGER PRIMARY KEY,
			BatchFirstPosition INTEGER,
			BatchEventCount INTEGER,
			AppendKind INTEGER,
			EventId TEXT NOT NULL,
			AggregateId TEXT NOT NULL,
			AggregateType TEXT NOT NULL,
			EventType TEXT NOT NULL,
			EventData BLOB,
			Metadata BLOB,
			Version INTEGER NOT NULL,
			Timestamp TEXT NOT NULL,
			-- Untenanted rows use the reserved '__untenanted__' tenant key BY DESIGN, matching Snapshots
			-- (see ARCHITECTURE.md, tenant isolation). NOT NULL is load-bearing for the same reason it is
			-- on Snapshots: SQLite treats NULLs as DISTINCT in a UNIQUE constraint, so a nullable tenant
			-- would never conflict and two writers appending the same version for the same untenanted
			-- aggregate would both succeed -- optimistic concurrency silently gone for exactly the rows a
			-- pre-tenancy database is made of.
			--
			-- No DEFAULT, matching the PostgreSQL and Oracle schemas: TenantId is part of the UNIQUE key,
			-- and a key column is not defaulted. The store binds the value explicitly on every insert.
			TenantId TEXT NOT NULL,
			-- The tenant participates in stream IDENTITY, not merely in read filters, so optimistic
			-- concurrency is per-tenant rather than global -- the same shape PostgreSQL's own create
			-- script declares. Without the term, two tenants sharing a natural
			-- aggregate id collide: tenant B's version probe reports -1 ("does not exist") while an append
			-- of version 0 hits tenant A's row and fails as a duplicate -- a conflict that never converges
			-- on retry, because the probe keeps reporting -1.
			UNIQUE(AggregateId, AggregateType, Version, TenantId)
		);
		""";

	/// <summary>
	/// The current snapshots schema. Single source for both the create path and the rebuild path so the
	/// two cannot drift: a rebuild that reproduced the schema separately would silently diverge from the
	/// table new databases get.
	/// </summary>
	private static string SnapshotsTableDdl(string table, bool ifNotExists) =>
		$"""
		CREATE TABLE {(ifNotExists ? "IF NOT EXISTS " : string.Empty)}[{table}] (
			Id INTEGER PRIMARY KEY AUTOINCREMENT,
			SnapshotId TEXT NOT NULL,
			AggregateId TEXT NOT NULL,
			AggregateType TEXT NOT NULL,
			Version INTEGER NOT NULL,
			Data BLOB NOT NULL,
			CreatedAt TEXT NOT NULL,
			-- Untenanted rows use the reserved '__untenanted__' tenant key BY DESIGN (see
			-- ARCHITECTURE.md, tenant isolation). NOT NULL is load-bearing: SQLite treats NULLs as
			-- DISTINCT in a UNIQUE constraint, so a nullable tenant would never conflict and every save
			-- would insert a duplicate row instead of updating the snapshot. The sentinel is
			-- collision-proof: Scoped() rejects it, so no real tenant can claim the untenanted
			-- partition. It replaced '', which is not portable - Oracle stores the empty string as
			-- NULL, so the same intent became a different value on that provider.
			--
			-- No DEFAULT, matching the PostgreSQL and Oracle schemas. TenantId is part of the UNIQUE
			-- key, and you do not default a key column: with a default, an INSERT that omitted the
			-- tenant would silently land the row in the untenanted partition, making "I forgot to
			-- supply the tenant" indistinguishable from "this row is deliberately untenanted." The
			-- store writes the sentinel explicitly on every save.
			TenantId TEXT NOT NULL,
			UNIQUE(AggregateId, AggregateType, TenantId)
		);
		""";

	/// <summary>
	/// Brings an already-existing events table onto the current stored representation, or refuses loudly
	/// if it cannot be brought there without discarding a row.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Same two shapes as <see cref="ReconcileSnapshotsTableAsync"/>, for the same reasons. The one
	/// material difference is <c>GlobalPosition</c>: unlike the snapshots table's surrogate <c>Id</c>
	/// (never read by any query this store issues), <c>GlobalPosition</c> is the global stream order
	/// returned to callers via <c>AppendResult.FirstEventPosition</c> and compared across processes. A
	/// rebuild MUST preserve the exact value for every existing row.
	/// <see cref="RebuildEventsTableWithTenantAsync"/> copies <c>GlobalPosition</c> explicitly rather than
	/// letting the staging table assign fresh values, which is what preserves them.
	/// </para>
	/// <para>
	/// This used to also require leaving SQLite's AUTOINCREMENT high-water mark (<c>sqlite_sequence</c>)
	/// above the largest carried-over value, because a freed rowid could otherwise be reused by a later
	/// append. That hazard is gone: the store no longer lets SQLite assign <c>GlobalPosition</c> at all.
	/// It allocates the value from the <c>{table}_Position</c> counter row inside the appending
	/// transaction, and that counter is seeded from the table's own <c>MAX(GlobalPosition)</c>, so a
	/// rebuilt table resumes above every value it carried over rather than depending on a side effect of
	/// the rowid allocator.
	/// </para>
	/// <para>
	/// NO TENANT COLUMN - the table predates tenant-aware event storage. The column cannot be added in
	/// place because it belongs to the UNIQUE key and SQLite cannot alter a constraint, so the table is
	/// rebuilt and every existing row is stamped with the untenanted sentinel. Collision-free by
	/// construction: the previous schema constrained UNIQUE(AggregateId, AggregateType, Version), so
	/// stamping one single tenant value keeps the resulting 4-tuple unique.
	/// </para>
	/// <para>
	/// TENANT COLUMN HOLDING THE EMPTY STRING - the table was written by a version that stored the
	/// untenanted partition as the empty string. Converging those rows CAN collide: an aggregate holding
	/// both an empty-string row and a sentinel row at the SAME version has two rows that would become one
	/// key, so the pre-flight refuses rather than letting the UPDATE half-apply.
	/// </para>
	/// <para>
	/// Both paths are idempotent - a second run finds nothing to do - and the destructive step is bounded
	/// by the <paramref name="table"/> argument, never by ambient state.
	/// </para>
	/// </remarks>
	/// <param name="connection">An open connection to the database holding the table.</param>
	/// <param name="table">The events table to reconcile.</param>
	/// <param name="cancellationToken">Cancellation token.</param>
	/// <exception cref="InvalidOperationException">
	/// The table holds both representations of the untenanted partition for one aggregate at one version,
	/// so it cannot be converged without discarding an event.
	/// </exception>
	private static async Task ReconcileEventsTableAsync(
		SqliteConnection connection,
		string table,
		CancellationToken cancellationToken)
	{
		var columns = (await SqliteCommands.QueryAsync(connection, static row => row.GetString(0),
				"SELECT name FROM pragma_table_info(@Table);",
				[("Table", table)],
				cancellationToken: cancellationToken).ConfigureAwait(false)).ToList();

		if (columns.Count == 0)
		{
			return;
		}

		if (!columns.Contains("TenantId", StringComparer.Ordinal))
		{
			await RebuildEventsTableWithTenantAsync(connection, table, cancellationToken).ConfigureAwait(false);
			return;
		}

		await ConvergeEmptyStringEventTenantRowsAsync(connection, table, cancellationToken).ConfigureAwait(false);
	}

	private static async Task RebuildEventsTableWithTenantAsync(
		SqliteConnection connection,
		string table,
		CancellationToken cancellationToken)
	{
		var staging = $"{table}_tenant_migration";

		await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

		// Rebuild rather than ALTER: TenantId joins the UNIQUE key, and SQLite cannot alter a constraint.
		// GlobalPosition is copied EXPLICITLY (not omitted, unlike the snapshots rebuild's surrogate Id) --
		// see the remarks on ReconcileEventsTableAsync for why that is load-bearing here. Every row is
		// preserved and stamped with the untenanted sentinel, which is where rows written before the store
		// had a tenant concept belong.
		var sql = $"""
			DROP TABLE IF EXISTS [{staging}];
			{EventsTableDdl(staging, ifNotExists: false)}
			INSERT INTO [{staging}] (GlobalPosition, EventId, AggregateId, AggregateType, EventType, EventData, Metadata, Version, Timestamp, TenantId)
				SELECT GlobalPosition, EventId, AggregateId, AggregateType, EventType, EventData, Metadata, Version, Timestamp, '{UntenantedTenantId}'
				FROM [{table}];
			DROP TABLE [{table}];
			ALTER TABLE [{staging}] RENAME TO [{table}];
			CREATE INDEX IF NOT EXISTS IX_{table}_AggregateId
				ON [{table}] (AggregateId, AggregateType, Version);
			""";

		_ = await SqliteCommands.ExecuteAsync(connection, sql, transaction: transaction, cancellationToken: cancellationToken)
			.ConfigureAwait(false);

		await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
	}

	private static async Task ConvergeEmptyStringEventTenantRowsAsync(
		SqliteConnection connection,
		string table,
		CancellationToken cancellationToken)
	{
		// Guard, then converge. Unlike the one-row-per-(aggregate,tenant) snapshots table, an events table
		// holds many rows per aggregate (one per version) -- so the collision check is scoped to the
		// (AggregateId, AggregateType, Version) triple, not the aggregate alone. Two rows collide only if
		// they would become the SAME stream position under the sentinel; different versions of the same
		// aggregate never collide with each other.
		var collision = await SqliteCommands.FirstAsync(connection, static row => new CollidingEvent { AggregateId = row.GetString(0), AggregateType = row.GetString(1), Version = row.GetInt64(2) },
				$"""
				SELECT older.AggregateId, older.AggregateType, older.Version
				FROM [{table}] AS older
				JOIN [{table}] AS converged
					ON converged.AggregateId = older.AggregateId
					AND converged.AggregateType = older.AggregateType
					AND converged.Version = older.Version
					AND converged.TenantId = @Sentinel
				WHERE older.TenantId = ''
				LIMIT 1;
				""",
				[("Sentinel", UntenantedTenantId)],
				cancellationToken: cancellationToken).ConfigureAwait(false);

		if (collision is not null)
		{
			throw new InvalidOperationException(
				$"Events table '{table}' holds two representations of the untenanted partition for " +
				$"aggregate '{collision.AggregateId}' of type '{collision.AggregateType}' at version " +
				$"{collision.Version}: one row stores the tenant as an empty string and another stores " +
				$"the reserved untenanted key. They cannot be merged automatically because both would " +
				$"occupy the same stream position. Delete or re-key whichever event is stale, then start " +
				$"the application again.");
		}

		_ = await SqliteCommands.ExecuteAsync(connection,
				$"UPDATE [{table}] SET TenantId = @Sentinel WHERE TenantId = '';",
				[("Sentinel", UntenantedTenantId)],
				cancellationToken: cancellationToken).ConfigureAwait(false);
	}

	/// <summary>
	/// Moves a single-tenant deployment's legacy untenanted rows onto the single-tenant identity, so rows
	/// written before the tenant context became a required dependency stay readable.
	/// </summary>
	/// <remarks>
	/// Same shape and same reason as <see cref="ConvergeUntenantedRowsToDefaultTenantAsync"/>: a
	/// single-tenant host used to write the reserved untenanted term because no tenant context was
	/// registered, and now resolves the framework's single-tenant identity instead -- without this, the
	/// earlier events become unreachable, and a stream that should replay from its history instead
	/// replays as if it never existed. Gated on the DEPLOYMENT MODE: a multi-tenant deployment's
	/// untenanted partition is a live partition, and converging it would move genuinely untenanted rows
	/// into the default tenant's stream.
	/// </remarks>
	private static async Task ConvergeUntenantedEventsToDefaultTenantAsync(
		SqliteConnection connection,
		string table,
		bool requireTenant,
		CancellationToken cancellationToken)
	{
		if (requireTenant)
		{
			return;
		}

		// Guard, then converge -- scoped to (AggregateId, AggregateType, Version), the same reasoning as
		// ConvergeEmptyStringEventTenantRowsAsync above.
		var collision = await SqliteCommands.FirstAsync(connection, static row => new CollidingEvent { AggregateId = row.GetString(0), AggregateType = row.GetString(1), Version = row.GetInt64(2) },
				$"""
				SELECT untenanted.AggregateId, untenanted.AggregateType, untenanted.Version
				FROM [{table}] AS untenanted
				JOIN [{table}] AS defaulted
					ON defaulted.AggregateId = untenanted.AggregateId
					AND defaulted.AggregateType = untenanted.AggregateType
					AND defaulted.Version = untenanted.Version
					AND defaulted.TenantId = @DefaultTenant
				WHERE untenanted.TenantId = @Sentinel
				LIMIT 1;
				""",
				[("Sentinel", UntenantedTenantId), ("DefaultTenant", TenantDefaults.DefaultTenantId)],
				cancellationToken: cancellationToken).ConfigureAwait(false);

		if (collision is not null)
		{
			throw new InvalidOperationException(
				$"Events table '{table}' holds events for aggregate '{collision.AggregateId}' of type " +
				$"'{collision.AggregateType}' at version {collision.Version} under both the reserved " +
				$"untenanted key and the single-tenant identity '{TenantDefaults.DefaultTenantId}'. This " +
				$"deployment is configured as single-tenant, so the untenanted rows would be moved onto " +
				$"the single-tenant identity - but that stream position already has one there, and both " +
				$"would occupy the same key. Delete or re-key whichever event is stale, then start the " +
				$"application again. If this host is actually multi-tenant, call AddMultiTenancy() so its " +
				$"untenanted rows are left alone.");
		}

		_ = await SqliteCommands.ExecuteAsync(connection,
				$"UPDATE [{table}] SET TenantId = @DefaultTenant WHERE TenantId = @Sentinel;",
				[("Sentinel", UntenantedTenantId), ("DefaultTenant", TenantDefaults.DefaultTenantId)],
				cancellationToken: cancellationToken).ConfigureAwait(false);
	}

	/// <summary>
	/// Brings an already-existing snapshots table onto the current stored representation, or refuses
	/// loudly if it cannot be brought there without discarding a row.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Two shapes reach this method, and they are reconciled differently because only one of them can
	/// collide.
	/// </para>
	/// <para>
	/// NO TENANT COLUMN - the table predates tenant-aware snapshots. Every read and write this store
	/// issues names <c>TenantId</c>, so without this step the store throws "no such column: TenantId"
	/// on every operation against the database. The column cannot be added in place because it belongs
	/// to the UNIQUE key and SQLite cannot alter a constraint, so the table is rebuilt and every
	/// existing row is stamped with the untenanted sentinel. This case is collision-free by
	/// construction: the previous schema constrained UNIQUE(AggregateId, AggregateType), so stamping
	/// one single tenant value keeps the resulting triple unique.
	/// </para>
	/// <para>
	/// TENANT COLUMN HOLDING THE EMPTY STRING - the table was written by a version that stored the
	/// untenanted partition as the empty string. Those rows are unreachable to the current equality
	/// predicate, which looks for the sentinel. Converging them CAN collide: a table holding both an
	/// empty-string row and a sentinel row for one (AggregateId, AggregateType) has two rows that would
	/// become one key, so the pre-flight refuses rather than letting the UPDATE half-apply and leave the
	/// table in a state neither representation describes.
	/// </para>
	/// <para>
	/// Both paths are idempotent - a second run finds nothing to do - and the destructive step is
	/// bounded by the <paramref name="table"/> argument, never by ambient state.
	/// </para>
	/// </remarks>
	/// <param name="connection">An open connection to the database holding the table.</param>
	/// <param name="table">The snapshots table to reconcile.</param>
	/// <param name="cancellationToken">Cancellation token.</param>
	/// <exception cref="InvalidOperationException">
	/// The table holds both representations of the untenanted partition for one aggregate, so it cannot
	/// be converged without discarding a snapshot.
	/// </exception>
	private static async Task ReconcileSnapshotsTableAsync(
		SqliteConnection connection,
		string table,
		CancellationToken cancellationToken)
	{
		var columns = (await SqliteCommands.QueryAsync(connection, static row => row.GetString(0),
				"SELECT name FROM pragma_table_info(@Table);",
				[("Table", table)],
				cancellationToken: cancellationToken).ConfigureAwait(false)).ToList();

		if (columns.Count == 0)
		{
			return;
		}

		if (!columns.Contains("TenantId", StringComparer.Ordinal))
		{
			await RebuildSnapshotsTableWithTenantAsync(connection, table, cancellationToken).ConfigureAwait(false);
			return;
		}

		await ConvergeEmptyStringTenantRowsAsync(connection, table, cancellationToken).ConfigureAwait(false);
	}

	private static async Task RebuildSnapshotsTableWithTenantAsync(
		SqliteConnection connection,
		string table,
		CancellationToken cancellationToken)
	{
		var staging = $"{table}_tenant_migration";

		await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

		// Rebuild rather than ALTER: TenantId joins the UNIQUE key, and SQLite cannot alter a constraint.
		// Every row is preserved and stamped with the untenanted sentinel, which is where rows written
		// before the store had a tenant concept belong.
		var sql = $"""
			DROP TABLE IF EXISTS [{staging}];
			{SnapshotsTableDdl(staging, ifNotExists: false)}
			INSERT INTO [{staging}] (SnapshotId, AggregateId, AggregateType, Version, Data, CreatedAt, TenantId)
				SELECT SnapshotId, AggregateId, AggregateType, Version, Data, CreatedAt, '{UntenantedTenantId}'
				FROM [{table}];
			DROP TABLE [{table}];
			ALTER TABLE [{staging}] RENAME TO [{table}];
			""";

		_ = await SqliteCommands.ExecuteAsync(connection, sql, transaction: transaction, cancellationToken: cancellationToken)
			.ConfigureAwait(false);

		await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
	}

	private static async Task ConvergeEmptyStringTenantRowsAsync(
		SqliteConnection connection,
		string table,
		CancellationToken cancellationToken)
	{
		// Guard, then converge. An aggregate holding BOTH representations cannot be converged: the two
		// rows would become one UNIQUE key. Fail naming the table and the colliding aggregate so the
		// operator can resolve it, rather than half-applying the UPDATE.
		var collision = await SqliteCommands.FirstAsync(connection, static row => new CollidingAggregate { AggregateId = row.GetString(0), AggregateType = row.GetString(1) },
				$"""
				SELECT older.AggregateId, older.AggregateType
				FROM [{table}] AS older
				JOIN [{table}] AS converged
					ON converged.AggregateId = older.AggregateId
					AND converged.AggregateType = older.AggregateType
					AND converged.TenantId = @Sentinel
				WHERE older.TenantId = ''
				LIMIT 1;
				""",
				[("Sentinel", UntenantedTenantId)],
				cancellationToken: cancellationToken).ConfigureAwait(false);

		if (collision is not null)
		{
			throw new InvalidOperationException(
				$"Snapshot table '{table}' holds two representations of the untenanted partition for " +
				$"aggregate '{collision.AggregateId}' of type '{collision.AggregateType}': one row stores " +
				$"the tenant as an empty string and another stores the reserved untenanted key. They cannot " +
				$"be merged automatically because both would occupy the same key. Delete or re-key whichever " +
				$"snapshot is stale, then start the application again.");
		}

		_ = await SqliteCommands.ExecuteAsync(connection,
				$"UPDATE [{table}] SET TenantId = @Sentinel WHERE TenantId = '';",
				[("Sentinel", UntenantedTenantId)],
				cancellationToken: cancellationToken).ConfigureAwait(false);
	}

	/// <summary>
	/// Moves a single-tenant deployment's legacy untenanted rows onto the single-tenant identity, so rows
	/// written before the tenant context became a required dependency stay readable.
	/// </summary>
	/// <remarks>
	/// <para>
	/// A single-tenant host used to write the reserved untenanted term, because no tenant context was
	/// registered and the store resolved no tenant. It now resolves the framework's single-tenant identity
	/// and reads with that term, so without this the earlier rows are silently unreachable -- the snapshot
	/// is not found, the aggregate replays from its first event, and nothing reports an error.
	/// </para>
	/// <para>
	/// Gated on the DEPLOYMENT MODE, not on what a context happens to resolve. In a multi-tenant deployment
	/// the untenanted partition is a live partition holding rows that genuinely belong to no tenant, and
	/// converging it would move those rows into the default tenant's data. That is the failure this guard
	/// exists to prevent, so a multi-tenant host is left untouched.
	/// </para>
	/// </remarks>
	private static async Task ConvergeUntenantedRowsToDefaultTenantAsync(
		SqliteConnection connection,
		string table,
		bool requireTenant,
		CancellationToken cancellationToken)
	{
		if (requireTenant)
		{
			return;
		}

		// Guard, then converge -- the same shape as the empty-string convergence above. An aggregate holding
		// BOTH terms cannot be converged: the two rows would collapse onto one UNIQUE key. Fail naming the
		// table and the aggregate so an operator can resolve it, rather than half-applying the UPDATE.
		var collision = await SqliteCommands.FirstAsync(connection, static row => new CollidingAggregate { AggregateId = row.GetString(0), AggregateType = row.GetString(1) },
				$"""
				SELECT untenanted.AggregateId, untenanted.AggregateType
				FROM [{table}] AS untenanted
				JOIN [{table}] AS defaulted
					ON defaulted.AggregateId = untenanted.AggregateId
					AND defaulted.AggregateType = untenanted.AggregateType
					AND defaulted.TenantId = @DefaultTenant
				WHERE untenanted.TenantId = @Sentinel
				LIMIT 1;
				""",
				[("Sentinel", UntenantedTenantId), ("DefaultTenant", TenantDefaults.DefaultTenantId)],
				cancellationToken: cancellationToken).ConfigureAwait(false);

		if (collision is not null)
		{
			throw new InvalidOperationException(
				$"Snapshot table '{table}' holds snapshots for aggregate '{collision.AggregateId}' of type " +
				$"'{collision.AggregateType}' under both the reserved untenanted key and the single-tenant " +
				$"identity '{TenantDefaults.DefaultTenantId}'. This deployment is configured as single-tenant, " +
				$"so the untenanted rows would be moved onto the single-tenant identity - but that aggregate " +
				$"already has one there, and both would occupy the same key. Delete or re-key whichever " +
				$"snapshot is stale, then start the application again. If this host is actually multi-tenant, " +
				$"call AddMultiTenancy() so its untenanted rows are left alone.");
		}

		_ = await SqliteCommands.ExecuteAsync(connection,
				$"UPDATE [{table}] SET TenantId = @DefaultTenant WHERE TenantId = @Sentinel;",
				[("Sentinel", UntenantedTenantId), ("DefaultTenant", TenantDefaults.DefaultTenantId)],
				cancellationToken: cancellationToken).ConfigureAwait(false);
	}

	private sealed class CollidingAggregate
	{
		public string AggregateId { get; init; } = string.Empty;

		public string AggregateType { get; init; } = string.Empty;
	}

	private sealed class CollidingEvent
	{
		public string AggregateId { get; init; } = string.Empty;

		public string AggregateType { get; init; } = string.Empty;

		public long Version { get; init; }
	}

	/// <summary>
	/// Resets the initialization state. For testing only.
	/// </summary>
	internal static void Reset() => Initialized.Clear();
}
