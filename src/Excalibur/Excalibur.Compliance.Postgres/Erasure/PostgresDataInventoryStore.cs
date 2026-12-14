// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;

using Dapper;

using Excalibur.Compliance.Erasure;
using Excalibur.Dispatch;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using Npgsql;

namespace Excalibur.Compliance.Postgres.Erasure;

/// <summary>
/// Postgres implementation of <see cref="IDataInventoryStore"/> and <see cref="IDataInventoryQueryStore"/> using Dapper.
/// </summary>
/// <remarks>
/// This store provides:
/// <list type="bullet">
/// <item>Persistence of data location registrations for GDPR compliance</item>
/// <item>Recording of discovered personal data locations per data subject</item>
/// <item>Query operations for RoPA (Records of Processing Activities) reporting</item>
/// <item>Support for automatic and manual data discovery</item>
/// </list>
/// </remarks>
public sealed partial class PostgresDataInventoryStore : IDataInventoryStore, IDataInventoryQueryStore, IDisposable
{
	private readonly PostgresDataInventoryStoreOptions _options;
	private readonly IDataSubjectHasher _dataSubjectHasher;
	private readonly ITenantContext _tenantContext;

	// Deployment MODE, read from TenantContextOptions.RequireTenant (set by AddMultiTenancy()). This is NOT
	// "is an ITenantContext present": the framework always registers a single-tenant default, so presence
	// would report every deployment as multi-tenant.
	private readonly bool _requireTenant;
	/// <summary>
	/// Gets the keyed tenant partition this store reads and writes under, resolved in one place so every
	/// statement it builds binds the same term.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Deployment mode decides the shape, and it is read from <see cref="TenantContextOptions.RequireTenant"/>
	/// -- the flag the multi-tenancy composition sets -- never inferred from whether an
	/// <see cref="ITenantContext"/> happens to be registered. The framework always registers a single-tenant
	/// default context, so presence would make every deployment look multi-tenant; worse, it made the stored
	/// term depend on whether some UNRELATED feature had registered a context, so two hosts with identical
	/// inventory configuration filed rows under different tenant identifiers.
	/// </para>
	/// <para>
	/// A single-tenant deployment binds the reserved untenanted partition -- a concrete term, never an absent
	/// one, and the same term this table's column defaults to. A multi-tenant deployment binds the resolved
	/// ambient tenant and fails closed when none is established.
	/// </para>
	/// </remarks>
	private KeyedTenantPartition CurrentTenantPartition =>
		_requireTenant ? KeyedTenantPartition.FromContext(_tenantContext) : KeyedTenantPartition.Untenanted;

	private readonly ILogger<PostgresDataInventoryStore> _logger;
	private readonly SemaphoreSlim _initLock = new(1, 1);
	private volatile bool _disposed;
	private volatile bool _initialized;

	/// <summary>
	/// Initializes a new instance of the <see cref="PostgresDataInventoryStore"/> class.
	/// </summary>
	/// <param name="options"> The store options, including schema and table names. </param>
	/// <param name="dataSubjectHasher"> Hashes data-subject identifiers before they reach storage. </param>
	/// <param name="logger"> The logger. </param>
	/// <param name="tenantContext">
	/// The ambient tenant context. Required: the store resolves its partition from here in multi-tenant
	/// mode, and a single-tenant host receives the framework default context, so there is no state in
	/// which the partition is undecided.
	/// </param>
	/// <param name="tenantContextOptions">
	/// The tenant-context options. Its <see cref="TenantContextOptions.RequireTenant"/> (set by
	/// <c>AddMultiTenancy()</c>) selects the deployment mode. Required, and required for the reason the
	/// mode must not be inferred: an omitted binding would be indistinguishable from a deliberate
	/// declaration of single-tenancy, and the two get different data.
	/// </param>
	public PostgresDataInventoryStore(
		IOptions<PostgresDataInventoryStoreOptions> options,
		IDataSubjectHasher dataSubjectHasher,
		ILogger<PostgresDataInventoryStore> logger,
		ITenantContext tenantContext,
		IOptions<TenantContextOptions> tenantContextOptions)
	{
		_options = options?.Value ?? throw new ArgumentNullException(nameof(options));
		_dataSubjectHasher = dataSubjectHasher ?? throw new ArgumentNullException(nameof(dataSubjectHasher));
		ArgumentNullException.ThrowIfNull(tenantContext);
		ArgumentNullException.ThrowIfNull(tenantContextOptions);
		_tenantContext = tenantContext;
		_requireTenant = tenantContextOptions.Value.RequireTenant;
		_logger = logger ?? throw new ArgumentNullException(nameof(logger));

		_options.Validate();
	}

	/// <summary>
	/// Resolves the tenant term every read and write of this store is confined to.
	/// </summary>
	/// <remarks>
	/// Identical semantics to the SQL Server store, deliberately: a consumer who swaps providers must get
	/// the same isolation guarantee, and a tenant term that differed between them would be a guarantee that
	/// depends on which database you happen to run.
	/// </remarks>
	private string CurrentTenantTerm =>
		CurrentTenantPartition.TenantId;

	/// <inheritdoc />
	public async Task SaveRegistrationAsync(
		DataLocationRegistration registration,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(registration);
		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		var sql = $@"
			INSERT INTO {_options.FullRegistrationsTableName}
				(table_name, field_name, tenant_id, data_category, data_subject_id_column, id_type,
				 key_id_column, tenant_id_column, description, store_kind, created_at, updated_at)
			VALUES
				(@TableName, @FieldName, @ScopedTenantId, @DataCategory, @DataSubjectIdColumn, @IdType,
				 @KeyIdColumn, @TenantIdColumn, @Description, @StoreKind, @Now, @Now)
			ON CONFLICT (table_name, field_name, tenant_id) DO UPDATE SET
				data_category = EXCLUDED.data_category,
				data_subject_id_column = EXCLUDED.data_subject_id_column,
				id_type = EXCLUDED.id_type,
				key_id_column = EXCLUDED.key_id_column,
				tenant_id_column = EXCLUDED.tenant_id_column,
				description = EXCLUDED.description,
				store_kind = EXCLUDED.store_kind,
				updated_at = EXCLUDED.updated_at";

		await using var connection = new NpgsqlConnection(_options.ConnectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		_ = await connection.ExecuteAsync(new CommandDefinition(sql, new
		{
			registration.TableName,
			registration.FieldName,
			registration.DataCategory,
			registration.DataSubjectIdColumn,
			IdType = (int)registration.IdType,
			registration.KeyIdColumn,
			registration.TenantIdColumn,
			// The tenant this registration BELONGS to; part of the ON CONFLICT key above so two tenants
			// registering the same table and field are two rows, not one overwriting the other.
			ScopedTenantId = CurrentTenantTerm,
			registration.Description,
			StoreKind = registration.StoreKind == DataStoreKind.Unknown ? null : registration.StoreKind.Value,
			Now = DateTimeOffset.UtcNow
		}, cancellationToken: cancellationToken, commandTimeout: _options.CommandTimeoutSeconds)).ConfigureAwait(false);

		LogSavedRegistration(registration.TableName, registration.FieldName);
	}

	/// <inheritdoc />
	public async Task<bool> RemoveRegistrationAsync(
		string tableName,
		string fieldName,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
		ArgumentException.ThrowIfNullOrWhiteSpace(fieldName);
		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		var sql = $@"
			DELETE FROM {_options.FullRegistrationsTableName}
			WHERE table_name = @TableName AND field_name = @FieldName
			  AND tenant_id = @ScopedTenantId";

		await using var connection = new NpgsqlConnection(_options.ConnectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		var affected = await connection.ExecuteAsync(new CommandDefinition(sql,
			new { TableName = tableName, FieldName = fieldName, ScopedTenantId = CurrentTenantTerm },
			cancellationToken: cancellationToken, commandTimeout: _options.CommandTimeoutSeconds)).ConfigureAwait(false);

		return affected > 0;
	}

	/// <inheritdoc />
	public async Task<IReadOnlyList<DataLocationRegistration>> GetAllRegistrationsAsync(
		CancellationToken cancellationToken)
	{
		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		var sql = $@"
			SELECT table_name, field_name, data_category, data_subject_id_column, id_type,
				   key_id_column, tenant_id_column, description, store_kind
			FROM {_options.FullRegistrationsTableName}
			WHERE tenant_id IN (@ScopedTenantId, @UntenantedTenantId)
			ORDER BY table_name, field_name";

		await using var connection = new NpgsqlConnection(_options.ConnectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		var rows = await connection.QueryAsync<RegistrationRow>(
			new CommandDefinition(sql,
				new { ScopedTenantId = CurrentTenantTerm, UntenantedTenantId = TenantScope.UntenantedSentinel },
				cancellationToken: cancellationToken, commandTimeout: _options.CommandTimeoutSeconds)).ConfigureAwait(false);

		return rows.Select(r => r.ToRegistration()).ToList();
	}

	/// <inheritdoc />
	public async Task RecordDiscoveredLocationAsync(
		DataLocation location,
		string dataSubjectId,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(location);
		ArgumentException.ThrowIfNullOrWhiteSpace(dataSubjectId);
		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		var dataSubjectIdHash = HashDataSubjectId(dataSubjectId);

		var sql = $@"
			INSERT INTO {_options.FullDiscoveredLocationsTableName}
				(data_subject_id_hash, table_name, field_name, record_id, tenant_id, data_category,
				 key_id, is_auto_discovered, created_at, updated_at)
			VALUES
				(@DataSubjectIdHash, @TableName, @FieldName, @RecordId, @ScopedTenantId, @DataCategory,
				 @KeyId, @IsAutoDiscovered, @Now, @Now)
			ON CONFLICT (data_subject_id_hash, table_name, field_name, record_id, tenant_id) DO UPDATE SET
				data_category = EXCLUDED.data_category,
				key_id = EXCLUDED.key_id,
				is_auto_discovered = EXCLUDED.is_auto_discovered,
				updated_at = EXCLUDED.updated_at";

		await using var connection = new NpgsqlConnection(_options.ConnectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		_ = await connection.ExecuteAsync(new CommandDefinition(sql, new
		{
			DataSubjectIdHash = dataSubjectIdHash,
			location.TableName,
			location.FieldName,
			location.RecordId,
			location.DataCategory,
			location.KeyId,
			location.IsAutoDiscovered,
			ScopedTenantId = CurrentTenantTerm,
			Now = DateTimeOffset.UtcNow
		}, cancellationToken: cancellationToken, commandTimeout: _options.CommandTimeoutSeconds)).ConfigureAwait(false);

		LogRecordedLocation(location.TableName, location.FieldName, dataSubjectIdHash);
	}

	/// <inheritdoc />
	public object? GetService(Type serviceType)
	{
		ArgumentNullException.ThrowIfNull(serviceType);

		if (serviceType == typeof(IDataInventoryQueryStore))
		{
			return this;
		}

		return null;
	}

	/// <inheritdoc />
	public async Task<IReadOnlyList<DataLocationRegistration>> FindRegistrationsForDataSubjectAsync(
		string dataSubjectId,
		DataSubjectIdType idType,
		string? tenantId,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(dataSubjectId);
		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		var whereClauses = new List<string> { "id_type = @IdType" };
		var parameters = new DynamicParameters();
		parameters.Add("IdType", (int)idType);

		// Scope, not a filter: added unconditionally from ambient context. The caller's tenantId argument
		// is deliberately not consulted - it previously produced tenant_id_column IS NOT NULL, a null-check
		// on a COLUMN NAME, so supplying a tenant and omitting one both returned every tenant's rows.
		// Untenanted registrations are included alongside the caller's own. A registration is schema
		// metadata — table, field, category — and names no person, so an untenanted one discloses nothing
		// about another tenant, while EXCLUDING it drops that field from the erasure sweep silently.
		// REGISTRATIONS ONLY: discovered locations, erasure requests and legal holds are subject-linked and
		// stay on strict equality.
		whereClauses.Add("tenant_id IN (@ScopedTenantId, @UntenantedTenantId)");
		parameters.Add("ScopedTenantId", CurrentTenantTerm);
		parameters.Add("UntenantedTenantId", TenantScope.UntenantedSentinel);
		_ = tenantId;

		var whereClause = string.Join(" AND ", whereClauses);

		var sql = $@"
			SELECT table_name, field_name, data_category, data_subject_id_column, id_type,
				   key_id_column, tenant_id_column, description, store_kind
			FROM {_options.FullRegistrationsTableName}
			WHERE {whereClause}
			ORDER BY table_name, field_name";

		await using var connection = new NpgsqlConnection(_options.ConnectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		var rows = await connection.QueryAsync<RegistrationRow>(
			new CommandDefinition(sql, parameters, cancellationToken: cancellationToken, commandTimeout: _options.CommandTimeoutSeconds)).ConfigureAwait(false);

		return rows.Select(r => r.ToRegistration()).ToList();
	}

	/// <inheritdoc />
	public Task<IReadOnlyList<DataLocation>> GetDiscoveredLocationsAsync(
		string dataSubjectId,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(dataSubjectId);
		return GetDiscoveredLocationsByHashAsync(HashDataSubjectId(dataSubjectId), cancellationToken);
	}

	/// <inheritdoc />
	public async Task<IReadOnlyList<DataLocation>> GetDiscoveredLocationsByHashAsync(
		string dataSubjectIdHash,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(dataSubjectIdHash);
		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		var sql = $@"
			SELECT table_name, field_name, data_category, record_id, key_id, is_auto_discovered
			FROM {_options.FullDiscoveredLocationsTableName}
			WHERE data_subject_id_hash = @DataSubjectIdHash AND tenant_id = @ScopedTenantId
			ORDER BY table_name, field_name";

		await using var connection = new NpgsqlConnection(_options.ConnectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		// ScopedTenantId MUST be bound. The scoping predicate was added to this query without its
		// parameter, so PostgreSQL resolved the unbound placeholder as an identifier and every call threw
		// 42703 "column scopedtenantid does not exist" — this read path did not work at all against a real
		// server. The SQL Server twin binds both terms and was unaffected, which is why running the shared
		// conformance kit against BOTH engines is what surfaced it.
		var rows = await connection.QueryAsync<DiscoveredLocationRow>(
			new CommandDefinition(
				sql,
				new
				{
					DataSubjectIdHash = dataSubjectIdHash,
					ScopedTenantId = CurrentTenantTerm,
				},
				cancellationToken: cancellationToken, commandTimeout: _options.CommandTimeoutSeconds)).ConfigureAwait(false);

		return rows.Select(r => r.ToDataLocation()).ToList();
	}

	/// <inheritdoc />
	public async Task<IReadOnlyList<DataMapEntry>> GetDataMapEntriesAsync(
		string? tenantId,
		CancellationToken cancellationToken)
	{
		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		// The data map is the record-of-processing-activities artefact handed to a regulator, and
		// auto-discovery exists precisely to surface personal data nobody registered. A map built from the
		// registrations table alone drops exactly the locations discovery was added to find, so the second
		// arm returns discovered locations that have no matching registration. Both arms carry the same
		// tenant predicate; neither widens the scope of the other.
		var sql = $@"
			SELECT r.table_name, r.field_name, r.data_category, r.description,
				   FALSE AS is_auto_discovered,
				   (SELECT COUNT(*) FROM {_options.FullDiscoveredLocationsTableName} d
				    WHERE d.table_name = r.table_name AND d.field_name = r.field_name
				      AND d.tenant_id = r.tenant_id) AS record_count
			FROM {_options.FullRegistrationsTableName} r
			WHERE r.tenant_id IN (@ScopedTenantId, @UntenantedTenantId)

			UNION ALL

			SELECT d.table_name, d.field_name, MIN(d.data_category) AS data_category,
				   CAST(NULL AS VARCHAR(1024)) AS description,
				   BOOL_OR(d.is_auto_discovered) AS is_auto_discovered,
				   COUNT(*) AS record_count
			FROM {_options.FullDiscoveredLocationsTableName} d
			WHERE d.tenant_id IN (@ScopedTenantId, @UntenantedTenantId)
			  AND NOT EXISTS (
				  SELECT 1 FROM {_options.FullRegistrationsTableName} r2
				  WHERE r2.table_name = d.table_name AND r2.field_name = d.field_name
					AND r2.tenant_id = d.tenant_id)
			GROUP BY d.table_name, d.field_name

			ORDER BY 1, 2";

		await using var connection = new NpgsqlConnection(_options.ConnectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		// Both terms MUST be bound. The scoping predicate was added to this query without its parameters,
		// so every call threw against a real server — a RoPA data map that cannot be produced at all. No
		// unit test caught it because none of them reach a database.
		var rows = await connection.QueryAsync<DataMapEntryRow>(
			new CommandDefinition(sql,
				new { ScopedTenantId = CurrentTenantTerm, UntenantedTenantId = TenantScope.UntenantedSentinel },
				cancellationToken: cancellationToken, commandTimeout: _options.CommandTimeoutSeconds)).ConfigureAwait(false);

		return rows.Select(r => r.ToDataMapEntry()).ToList();
	}

	private string HashDataSubjectId(string dataSubjectId) =>
		_dataSubjectHasher.HashDataSubjectId(dataSubjectId);

	[LoggerMessage(LogLevel.Debug, "Saved data inventory registration for {TableName}.{FieldName}")]
	private partial void LogSavedRegistration(string tableName, string fieldName);

	[LoggerMessage(LogLevel.Debug, "Recorded discovered location {TableName}.{FieldName} for data subject hash {DataSubjectIdHash}")]
	private partial void LogRecordedLocation(string tableName, string fieldName, string dataSubjectIdHash);

	[LoggerMessage(LogLevel.Debug, "Ensured Postgres data inventory schema and tables exist")]
	private partial void LogSchemaEnsured();

	/// <summary>
	/// Provisions the schema once, however many callers arrive together.
	/// </summary>
	/// <remarks>
	/// Without the lock every concurrent first caller ran the provisioning body: the flag is only
	/// set after the work completes, so each of them reads it as false and proceeds. The DDL is
	/// written to be idempotent, but concurrent CREATE ... IF NOT EXISTS statements can still
	/// collide in the catalog, and a body that assigns more than one field would leave a later
	/// caller reading a field its predecessor had not reached yet. The re-check inside the lock is
	/// what makes it exactly once rather than merely serialised.
	/// </remarks>
	private async Task EnsureInitializedAsync(CancellationToken cancellationToken)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);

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

			await InitializeCoreAsync(cancellationToken).ConfigureAwait(false);
			_initialized = true;
		}
		finally
		{
			_ = _initLock.Release();
		}
	}

	/// <summary>
	/// Releases the initialisation lock.
	/// </summary>
	/// <remarks>
	/// The flag is set before anything is released, so a caller that races disposal is refused by
	/// the guard above rather than reaching a half-torn-down store. This mirrors how the framework
	/// disposes its own lazily-connected caches.
	/// </remarks>
	public void Dispose()
	{
		if (_disposed)
		{
			return;
		}

		_disposed = true;
		_initLock?.Dispose();
	}

	private async Task InitializeCoreAsync(CancellationToken cancellationToken)
	{
		if (_options.AutoCreateSchema)
		{
			await CreateSchemaIfNotExistsAsync(cancellationToken).ConfigureAwait(false);
		}
		else
		{
			await VerifySchemaExistsAsync(cancellationToken).ConfigureAwait(false);
		}

		// Both checks below run on BOTH paths, and the auto-create path is the one that needs them.
		// CREATE TABLE IF NOT EXISTS guards on table EXISTENCE, so against a database provisioned before a
		// column was added it creates nothing and reports success — the table is there, it is simply the
		// wrong shape. Neither this nor the verify-disabled call above notices a missing column on the
		// auto-create path unless it runs here too.
		//
		// The tenant-discriminator check runs first because it names the one specific, shipped migration
		// script for the single most likely historical gap; VerifySchemaExistsAsync's full-shape check
		// (which the auto-create path would otherwise never reach) then covers every other column with a
		// general "run the migration scripts" message.
		await VerifyTenantDiscriminatorAsync(cancellationToken).ConfigureAwait(false);

		if (_options.AutoCreateSchema)
		{
			await VerifySchemaExistsAsync(cancellationToken).ConfigureAwait(false);
		}
	}

	/// <summary>
	/// Confirms both tables carry the <c>tenant_id</c> discriminator every statement this store issues binds.
	/// </summary>
	/// <remarks>
	/// A database whose inventory tables predate the discriminator is not merely missing an optimization: its
	/// rows carry no ownership at all, so the isolation this store advertises cannot hold for it. Failing at
	/// startup, naming the migration, is the only honest outcome — the alternative is answering a scoped read
	/// from a relation that cannot express scope.
	/// </remarks>
	/// <exception cref="InvalidOperationException">A required table lacks the tenant discriminator.</exception>
	private async Task VerifyTenantDiscriminatorAsync(CancellationToken cancellationToken)
	{
		// Resolved through to_regclass rather than by splitting the configured name: the option already
		// carries a quoted, schema-qualified identifier and re-parsing it here would be a second place to
		// get quoting wrong.
		const string ColumnExistsSql =
			"SELECT EXISTS (SELECT 1 FROM pg_attribute " +
			"WHERE attrelid = to_regclass(@TableName) AND attname = 'tenant_id' AND NOT attisdropped)";

		await using var connection = new NpgsqlConnection(_options.ConnectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		foreach (var tableName in new[] { _options.FullRegistrationsTableName, _options.FullDiscoveredLocationsTableName })
		{
			var hasColumn = await connection.ExecuteScalarAsync<bool>(
				new CommandDefinition(
					ColumnExistsSql,
					new { TableName = tableName },
					cancellationToken: cancellationToken,
					commandTimeout: _options.CommandTimeoutSeconds)).ConfigureAwait(false);

			if (!hasColumn)
			{
				throw new InvalidOperationException(
					$"Table '{tableName}' exists but has no 'tenant_id' column, so it cannot record which tenant a "
					+ "row belongs to. This is the shape created before the tenant discriminator was introduced; "
					+ "enabling automatic schema creation will NOT repair it, because that path only creates tables "
					+ "that are absent. Re-provision this table from the shipped create script -- "
					+ "there is no in-place upgrade from the pre-tenant shape. Until then every "
					+ "read would be unable to distinguish one tenant's registrations from another's.");
			}
		}
	}

	/// <summary>
	/// Confirms the required tables exist, and carry every column this store's statements bind, when
	/// automatic provisioning is disabled.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Reading the COLUMN catalogue rather than the table catalogue is the whole point of this method. A
	/// probe that asks only whether the table exists reports healthy on precisely the database that is
	/// broken: one provisioned before a column was added, where the table is present and the wrong shape.
	/// The consumer then gets a dead store plus a check that told them it was fine, and the real failure
	/// arrives later as a raw undefined_column far from its cause. Automatic schema creation does not
	/// repair that database either — CREATE TABLE IF NOT EXISTS only creates tables that are absent.
	/// </para>
	/// <para>
	/// Resolved through to_regclass rather than by splitting the configured name: the option already
	/// carries a qualified identifier and to_regclass parses it the way the statements do. attnum > 0
	/// excludes system columns; NOT attisdropped excludes columns dropped but not yet vacuumed, which
	/// still occupy a pg_attribute row and would otherwise read as present.
	/// </para>
	/// </remarks>
	/// <exception cref="InvalidOperationException">
	/// A required table is absent, or is present but missing columns this store's statements bind.
	/// </exception>
	private async Task VerifySchemaExistsAsync(CancellationToken cancellationToken)
	{
		const string ColumnsSql =
			"SELECT attname FROM pg_attribute " +
			"WHERE attrelid = to_regclass(@TableName) AND attnum > 0 AND NOT attisdropped";

		await using var connection = new NpgsqlConnection(_options.ConnectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		foreach (var (tableName, requiredColumns) in RequiredSchema)
		{
			var actualColumns = (await connection.QueryAsync<string>(
				new CommandDefinition(
					ColumnsSql,
					new { TableName = tableName },
					cancellationToken: cancellationToken,
					commandTimeout: _options.CommandTimeoutSeconds)).ConfigureAwait(false)).ToList();

			// No columns at all means no such table: to_regclass returns NULL for a table that does not
			// exist, so the same query answers both questions and they stay in step.
			if (actualColumns.Count == 0)
			{
				throw new InvalidOperationException(
					$"Required table '{tableName}' does not exist and automatic schema creation is disabled. " +
					$"Either create the schema out of band, or set {nameof(PostgresDataInventoryStoreOptions)}."
					+ $"{nameof(PostgresDataInventoryStoreOptions.AutoCreateSchema)} to true to provision it on startup.");
			}

			// Named, not counted. An operator reading this at startup needs to know WHICH columns are absent
			// to choose the migration; "the schema is stale" sends them to diff it by hand.
			var missing = requiredColumns
				.Where(required => !actualColumns.Contains(required, StringComparer.Ordinal))
				.ToList();

			if (missing.Count > 0)
			{
				throw new InvalidOperationException(
					$"Table '{tableName}' exists but is missing {missing.Count} column(s) that this store's "
					+ $"statements bind: {string.Join(", ", missing)}. This is a schema provisioned before those "
					+ "columns were introduced. Enabling automatic schema creation will NOT repair it, because "
					+ "that path only creates tables that are absent. Re-provision this table from the shipped create script -- "
					+ "there is no in-place upgrade from the pre-tenant shape.");
			}
		}
	}

	/// <summary>
	/// Gets the columns every statement this store issues binds, per table.
	/// </summary>
	/// <remarks>
	/// Kept beside the statements it mirrors: a column added to a CREATE/INSERT above without a line here
	/// is a column the verification stops covering, which returns this check to the existence-only
	/// behaviour it exists to replace. Compared with <see cref="StringComparer.Ordinal"/> because
	/// PostgreSQL folds unquoted identifiers to lower case and stores them that way, so these are written
	/// as the catalogue holds them rather than relying on a case-insensitive match to paper over a mismatch.
	/// </remarks>
	private IEnumerable<(string TableName, string[] RequiredColumns)> RequiredSchema =>
	[
		(_options.FullRegistrationsTableName,
		[
			"table_name", "field_name", "data_category", "data_subject_id_column", "id_type",
			"key_id_column", "tenant_id_column", "description", "store_kind", "created_at", "updated_at",
			"tenant_id",
		]),
		(_options.FullDiscoveredLocationsTableName,
		[
			"data_subject_id_hash", "table_name", "field_name", "record_id", "data_category", "key_id",
			"is_auto_discovered", "created_at", "updated_at", "tenant_id",
		]),
	];

	private async Task CreateSchemaIfNotExistsAsync(CancellationToken cancellationToken)
	{
		var createSchemaSql = $@"CREATE SCHEMA IF NOT EXISTS ""{_options.SchemaName}""";

		var createRegistrationsTableSql = $@"
			CREATE TABLE IF NOT EXISTS {_options.FullRegistrationsTableName} (
				table_name VARCHAR(256) NOT NULL,
				field_name VARCHAR(256) NOT NULL,
				data_category VARCHAR(256) NOT NULL,
				data_subject_id_column VARCHAR(256) NOT NULL,
				id_type INT NOT NULL,
				key_id_column VARCHAR(256) NOT NULL,
				tenant_id_column VARCHAR(256) NULL,
				description VARCHAR(1000) NULL,
				-- Every statement this store issues binds store_kind, so the auto-create path must
				-- declare it. It did not, and the omission was invisible here: the table was created
				-- successfully and the first registration write then failed on the missing column.
				-- Type matches the shipped migration exactly, so a database provisioned by either
				-- route ends up the same shape.
				store_kind VARCHAR(64) NULL,
				created_at TIMESTAMPTZ NOT NULL,
				updated_at TIMESTAMPTZ NOT NULL,
				tenant_id VARCHAR(64) COLLATE ""C"" NOT NULL DEFAULT '{TenantScope.UntenantedSentinel}',
				PRIMARY KEY (table_name, field_name, tenant_id)
			)";

		var createRegistrationsIndexSql = $@"
			CREATE INDEX IF NOT EXISTS ix_{_options.RegistrationsTableName}_category
				ON {_options.FullRegistrationsTableName} (data_category)";

		var createDiscoveredLocationsTableSql = $@"
			CREATE TABLE IF NOT EXISTS {_options.FullDiscoveredLocationsTableName} (
				data_subject_id_hash VARCHAR(128) NOT NULL,
				table_name VARCHAR(256) NOT NULL,
				field_name VARCHAR(256) NOT NULL,
				record_id VARCHAR(256) NOT NULL,
				data_category VARCHAR(256) NOT NULL,
				key_id VARCHAR(256) NOT NULL,
				is_auto_discovered BOOLEAN NOT NULL DEFAULT TRUE,
				created_at TIMESTAMPTZ NOT NULL,
				updated_at TIMESTAMPTZ NOT NULL,
				tenant_id VARCHAR(64) COLLATE ""C"" NOT NULL DEFAULT '{TenantScope.UntenantedSentinel}',
				PRIMARY KEY (data_subject_id_hash, table_name, field_name, record_id, tenant_id)
			)";

		var createDiscoveredLocationsIndexesSql = $@"
			CREATE INDEX IF NOT EXISTS ix_{_options.DiscoveredLocationsTableName}_subject
				ON {_options.FullDiscoveredLocationsTableName} (data_subject_id_hash);
			CREATE INDEX IF NOT EXISTS ix_{_options.DiscoveredLocationsTableName}_table
				ON {_options.FullDiscoveredLocationsTableName} (table_name, field_name)";

		await using var connection = new NpgsqlConnection(_options.ConnectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		_ = await connection.ExecuteAsync(new CommandDefinition(createSchemaSql, cancellationToken: cancellationToken, commandTimeout: _options.CommandTimeoutSeconds))
			.ConfigureAwait(false);
		_ = await connection.ExecuteAsync(new CommandDefinition(createRegistrationsTableSql, cancellationToken: cancellationToken, commandTimeout: _options.CommandTimeoutSeconds))
			.ConfigureAwait(false);
		_ = await connection.ExecuteAsync(new CommandDefinition(createRegistrationsIndexSql, cancellationToken: cancellationToken, commandTimeout: _options.CommandTimeoutSeconds))
			.ConfigureAwait(false);
		_ = await connection.ExecuteAsync(new CommandDefinition(createDiscoveredLocationsTableSql, cancellationToken: cancellationToken, commandTimeout: _options.CommandTimeoutSeconds))
			.ConfigureAwait(false);
		_ = await connection.ExecuteAsync(new CommandDefinition(createDiscoveredLocationsIndexesSql, cancellationToken: cancellationToken, commandTimeout: _options.CommandTimeoutSeconds))
			.ConfigureAwait(false);

		LogSchemaEnsured();
	}

	[SuppressMessage("Performance", "CA1812:Avoid uninstantiated internal classes", Justification = "Dapper materializes this type.")]
	private sealed class RegistrationRow
	{
		// ReSharper disable InconsistentNaming - Column names use snake_case
		public string table_name { get; init; } = string.Empty;
		public string field_name { get; init; } = string.Empty;
		public string data_category { get; init; } = string.Empty;
		public string data_subject_id_column { get; init; } = string.Empty;
		public int id_type { get; init; }
		public string key_id_column { get; init; } = string.Empty;
		public string? tenant_id_column { get; init; }
		public string? description { get; init; }

		// Nullable so a row written before the column existed reads as Unknown rather than failing: an
		// unclassified registration is offered to no contributor and therefore discharges nothing.
		public string? store_kind { get; init; }
		// ReSharper restore InconsistentNaming

		public DataLocationRegistration ToRegistration() => new()
		{
			TableName = table_name,
			FieldName = field_name,
			DataCategory = data_category,
			DataSubjectIdColumn = data_subject_id_column,
			IdType = (DataSubjectIdType)id_type,
			StoreKind = string.IsNullOrWhiteSpace(store_kind) ? DataStoreKind.Unknown : DataStoreKind.Create(store_kind),
			KeyIdColumn = key_id_column,
			TenantIdColumn = tenant_id_column,
			Description = description
		};
	}

	[SuppressMessage("Performance", "CA1812:Avoid uninstantiated internal classes", Justification = "Dapper materializes this type.")]
	private sealed class DiscoveredLocationRow
	{
		// ReSharper disable InconsistentNaming - Column names use snake_case
		public string table_name { get; init; } = string.Empty;
		public string field_name { get; init; } = string.Empty;
		public string data_category { get; init; } = string.Empty;
		public string record_id { get; init; } = string.Empty;
		public string key_id { get; init; } = string.Empty;
		public bool is_auto_discovered { get; init; }
		// ReSharper restore InconsistentNaming

		public DataLocation ToDataLocation() => new()
		{
			TableName = table_name,
			FieldName = field_name,
			DataCategory = data_category,
			RecordId = record_id,
			KeyId = key_id,
			IsAutoDiscovered = is_auto_discovered
		};
	}

	[SuppressMessage("Performance", "CA1812:Avoid uninstantiated internal classes", Justification = "Dapper materializes this type.")]
	private sealed class DataMapEntryRow
	{
		// ReSharper disable InconsistentNaming - Column names use snake_case
		public string table_name { get; init; } = string.Empty;
		public string field_name { get; init; } = string.Empty;
		public string data_category { get; init; } = string.Empty;
		public bool is_auto_discovered { get; init; }
		public long record_count { get; init; }
		public string? description { get; init; }
		// ReSharper restore InconsistentNaming

		public DataMapEntry ToDataMapEntry() => new()
		{
			TableName = table_name,
			FieldName = field_name,
			DataCategory = data_category,
			IsAutoDiscovered = is_auto_discovered,
			RecordCount = record_count,
			Description = description
		};
	}
}
