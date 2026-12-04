// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;

using Dapper;

using Excalibur.Dispatch;

using Excalibur.Compliance.Erasure;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using Npgsql;

namespace Excalibur.Compliance.Postgres.Erasure;

/// <summary>
/// Postgres implementation of <see cref="ILegalHoldStore"/> and <see cref="ILegalHoldQueryStore"/> using Dapper.
/// </summary>
/// <remarks>
/// This store provides:
/// <list type="bullet">
/// <item>CRUD operations for legal holds that block GDPR erasure</item>
/// <item>Query operations for listing and filtering holds</item>
/// <item>Support for GDPR Article 17(3) exception tracking</item>
/// <item>Automatic expiration detection for hold lifecycle management</item>
/// </list>
/// </remarks>
public sealed partial class PostgresLegalHoldStore : ILegalHoldStore, ILegalHoldQueryStore, IDisposable
{
	private readonly PostgresLegalHoldStoreOptions _options;

	// The lock every hold write is taken under, and the object this store presents as its ordering
	// capability. Null when the connection string does not name its database: no lock, and no claim.
	private readonly PostgresErasureHoldOrdering? _holdOrdering;
	private readonly ILogger<PostgresLegalHoldStore> _logger;
	private readonly TimeProvider _timeProvider;
	private readonly SemaphoreSlim _initLock = new(1, 1);
	private readonly ITenantContext _tenantContext;
	/// <summary>
	/// Gets the tenant scope this store runs under, resolved in one place so every statement it builds binds
	/// the same term. The tenant context is required, and the conversion yields either a scoped term or the
	/// reserved untenanted sentinel &#8212; never an absent one, so there is no state in which the partition is
	/// undecided. A single-tenant host receives the framework default context and operates as the one canonical
	/// tenant; it does not cause the predicate to be omitted.
	/// </summary>
	private TenantScope CurrentTenantScope =>
		TenantScope.FromContext(_tenantContext);

	private readonly bool _requireTenant;
	private volatile bool _disposed;
	private volatile bool _initialized;

	/// <summary>
	/// Gets the tenant scope bound to every tenant-facing statement, for both the write and the match.
	/// </summary>
	/// <remarks>
	/// <para>
	/// This is the single place the tenant term is derived. Every tenant-facing statement in this class
	/// reads it; none binds a tenant value by hand. That is what makes the leak inexpressible: the defect
	/// was that each read <em>branched on a caller-supplied nullable</em>, so a caller who passed nothing
	/// got no predicate at all and a caller who passed another tenant's identifier got that tenant's holds.
	/// With the term derived here, there is no per-call-site opportunity to omit it, and a caller-supplied
	/// identifier can only ever be <em>added</em> to it — narrowing the result, never widening it.
	/// </para>
	/// <para>
	/// Deployment mode decides the shape, and it is read from this store's own configuration rather than
	/// inferred from a missing tenant term. A deployment that has not opted into multi-tenancy emits
	/// no predicate, no bound parameter, and rows keep whatever tenant value
	/// the caller supplied — byte-identical to the single-tenant behaviour, so no stored hold becomes
	/// unreachable. Mode is "did the consumer opt in", read from
	/// <see cref="TenantContextOptions.RequireTenant"/>, and deliberately not "is an
	/// <see cref="ITenantContext"/> present" — the framework always registers a single-tenant default.
	/// </para>
	/// <para>
	/// Multi-tenancy active with no resolved tenant fails closed: it throws rather than reaching a
	/// predicate-less statement. A missing context is the same failure and is stated as such, because
	/// degrading it to an unscoped read would emit no predicate at all.
	/// </para>
	/// </remarks>
	/// <exception cref="TenantRequiredException">
	/// Multi-tenancy is active but no ambient tenant is established.
	/// </exception>
	private TenantScope AmbientScope
	{
		get
		{
			if (!_requireTenant)
			{
				return TenantScope.Untenanted;
			}

			return CurrentTenantScope;
		}
	}

	/// <summary>
	/// Builds the tenant predicate for a legal-hold MUTATION, which is strict equality rather than the
	/// read form's <c>OR tenant is absent</c>.
	/// </summary>
	/// <remarks>
	/// The asymmetry between reading and mutating is the whole point, and getting it wrong fails open on a
	/// blocking control. A tenant must SEE a global hold, because it blocks that tenant's erasures. A tenant
	/// must not MUTATE one: reusing the read predicate here would let any tenant match the global row and
	/// write its own tenant onto it, re-homing an estate-wide preservation order into a single tenant's
	/// partition and silently lifting it for everyone else. Releasing or re-homing a global hold is an
	/// estate-level act, so a tenant-facing mutation matches only rows the tenant actually owns.
	/// </remarks>
	private string TenantOwnershipPredicate(string column) =>
		_requireTenant ? $" AND {column} = @AmbientTenantId" : string.Empty;

	/// <summary>
	/// Builds the tenant predicate for a legal-hold read.
	/// </summary>
	/// <remarks>
	/// <para>
	/// A hold with no tenant is a <em>global</em> hold that blocks erasure for every tenant, so the term is
	/// <c>tenant matches OR the hold is global</c> rather than a bare equality. A bare equality would drop
	/// global holds from a tenant's view, and a legal hold is a control that <em>blocks</em> erasure —
	/// losing one does not fail safe, it erases data a court order says to keep. It still excludes every
	/// other tenant's holds, which is the isolation this exists to provide.
	/// </para>
	/// <para>
	/// "Global" has TWO spellings on the wire, and both are matched on purpose.
	/// </para>
	/// <para>
	/// The reserved sentinel is the current one: the column is total, so a hold with no tenant holds a
	/// value rather than the absence of one. It is bound as a PARAMETER rather than written as a literal,
	/// so the reserved term is stated once in the framework and never re-spelled in SQL where a typo
	/// would silently match nothing.
	/// </para>
	/// <para>
	/// <c>IS NULL</c> is the legacy one, and it is TRANSITION TOLERANCE rather than dead weight. A
	/// consumer who upgrades this package before running the migration that makes the column total still
	/// has NULL in every global row. Without this arm their global holds would go dark the moment they
	/// upgraded — and because a hold blocks erasure, going dark means erasing data a court order says to
	/// keep. The arm costs an unsatisfiable disjunct once the column is <c>NOT NULL</c>.
	/// </para>
	/// <para>
	/// It is removable when a release no longer supports upgrading from a pre-migration database — that
	/// is the condition, and nothing else. Removing it because the column is total in a fresh install
	/// would strand exactly the consumers it exists for.
	/// </para>
	/// </remarks>
	private string TenantPredicate(string column) =>
		_requireTenant ? $" AND {TenantMatchClause(column)}" : string.Empty;

	/// <summary>
	/// The single spelling of "this hold is visible to the scoped tenant", shared by the suffix form above
	/// and by the query builders that assemble a <c>WHERE</c> list instead of appending a suffix.
	/// </summary>
	/// <param name="column">The tenant column to match, as named in the statement being built.</param>
	/// <param name="tenantParameter">
	/// The bound parameter naming the tenant to match — the ambient one by default, or the caller's own
	/// argument on the query paths that accept one.
	/// </param>
	/// <returns>The parenthesised match term, with no leading conjunction.</returns>
	/// <remarks>
	/// <para>
	/// This exists because the same disjunction was previously written out at three separate places in
	/// this class, and the two forms are not interchangeable — one appends <c>" AND ..."</c> to finished
	/// SQL, the other adds a bare term to a list that is joined later. Three copies of a predicate whose
	/// arms encode which holds a tenant can SEE is three chances to update two of them: a copy left on
	/// the old spelling does not fail, it silently stops matching global holds on whichever read path it
	/// governs, and erasure then proceeds against data a court order says to keep. Stating it once makes
	/// that divergence inexpressible rather than merely unlikely.
	/// </para>
	/// <para>
	/// The parameter is named rather than fixed because the caller-supplied tenant term must be the SAME
	/// disjunction as the ambient one. It used to be a bare equality, which made every query that accepted
	/// a tenant argument contradict itself: the ambient term admitted a global hold and the caller's term
	/// discarded it in the same statement. A caller who named their own tenant therefore received a result
	/// with every global preservation order removed, and erasure — which is irreversible — proceeded
	/// against data a court order says to keep. Stating both terms here is what stops them drifting apart
	/// again.
	/// </para>
	/// </remarks>
	private static string TenantMatchClause(string column, string tenantParameter = "@AmbientTenantId") =>
		$"({column} IN ({tenantParameter}, @UntenantedTenantId) OR {column} IS NULL)";

	/// <summary>
	/// The NOT-LAPSED half of "in force", shared by the three in-force queries so they cannot drift apart.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <b>In force is the CONJUNCTION of two independent facts.</b> <c>is_active</c> answers whether the
	/// hold was RELEASED -- an act, with an actor, a time and a reason. <c>expires_at</c> answers whether
	/// the stated period has LAPSED -- the passage of time. Neither implies the other, and filtering on the
	/// release flag alone reported a lapsed hold as in force forever, which refuses an erasure that should
	/// proceed and leaves the obligation permanently undischarged with nothing recording why.
	/// </para>
	/// <para>
	/// <b>A NULL expiry is in force</b>, which is the indefinite hold -- the commonest kind -- and the
	/// reason the term is a disjunction rather than a bare comparison.
	/// </para>
	/// <para>
	/// <b>The instant is a parameter read ONCE per call, never <c>NOW()</c> per row.</b> A server-side
	/// clock evaluated per row can straddle an expiry boundary inside one statement, and the erasure gate
	/// unions two of these reads, so one pinned instant is what makes that union simultaneously true.
	/// </para>
	/// <para>
	/// This does NOT belong on the expired-hold sweep, which asks the complementary question -- "what has
	/// lapsed but is not yet released?" -- and composes the same two facts the other way. A uniform
	/// "add an expiry term everywhere" edit would ask that query for holds both lapsed and not lapsed.
	/// </para>
	/// </remarks>
	private const string NotLapsedClause = "(expires_at IS NULL OR expires_at > @AsOf)";

	/// <summary>
	/// Initializes a new instance of the <see cref="PostgresLegalHoldStore"/> class on the system clock.
	/// </summary>
	/// <param name="options">See the overload that takes a <see cref="TimeProvider"/>.</param>
	/// <param name="logger">See the overload that takes a <see cref="TimeProvider"/>.</param>
	/// <param name="tenantContext">See the overload that takes a <see cref="TimeProvider"/>.</param>
	/// <param name="tenantContextOptions">See the overload that takes a <see cref="TimeProvider"/>.</param>
	public PostgresLegalHoldStore(
		IOptions<PostgresLegalHoldStoreOptions> options,
		ILogger<PostgresLegalHoldStore> logger,
		ITenantContext tenantContext,
		IOptions<TenantContextOptions> tenantContextOptions)
		: this(options, logger, tenantContext, tenantContextOptions, TimeProvider.System)
	{
	}

	/// <summary>
	/// Initializes a new instance of the <see cref="PostgresLegalHoldStore"/> class.
	/// </summary>
	/// <param name="options">The configuration options.</param>
	/// <param name="logger">The logger instance.</param>
	/// <param name="tenantContext">
	/// Ambient tenant context. Under multi-tenancy every tenant-facing statement carries the resolved
	/// tenant, and the write path stamps it rather than the value on the incoming hold, so one tenant cannot
	/// place a hold into another tenant's partition. <c>GetExpiredHoldsAsync</c> is deliberately estate-wide
	/// and documented as such at its call site.
	/// </param>
	/// <param name="tenantContextOptions">
	/// The tenant-context options. Its <see cref="TenantContextOptions.RequireTenant"/> (set by
	/// <c>AddMultiTenancy()</c>) selects the deployment mode. Required: it used to be nullable and fold a
	/// missing value onto single-tenant, so omitting the registration silently selected the mode that
	/// applies no tenant predicate - a decision nobody made, taken by default, on the path that decides
	/// isolation. The registration extensions call <c>AddDefaultTenantContext()</c> first, so the value
	/// always resolves; a host that reaches this constructor without one is misconfigured and says so.
	/// </param>
	/// <param name="timeProvider">
	/// The clock the expiry sweep reads the current instant from.
	/// </param>
	public PostgresLegalHoldStore(
		IOptions<PostgresLegalHoldStoreOptions> options,
		ILogger<PostgresLegalHoldStore> logger,
		ITenantContext tenantContext,
		IOptions<TenantContextOptions> tenantContextOptions,
		TimeProvider timeProvider)
	{
		_timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
		_options = options?.Value ?? throw new ArgumentNullException(nameof(options));
		_holdOrdering = PostgresErasureHoldOrdering.TryCreate(_options.ConnectionString);
		_logger = logger ?? throw new ArgumentNullException(nameof(logger));
		_tenantContext = tenantContext ?? throw new ArgumentNullException(nameof(tenantContext));
		_requireTenant = (tenantContextOptions ?? throw new ArgumentNullException(nameof(tenantContextOptions)))
			.Value.RequireTenant;

		_options.Validate();
	}

	/// <inheritdoc />
	public async Task SaveHoldAsync(
		LegalHold hold,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(hold);
		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		var sql = $@"
			INSERT INTO {_options.FullTableName}
				(hold_id, data_subject_id_hash, id_type, tenant_id, basis_v2, case_reference,
				 description, is_active, expires_at, created_by, created_at,
				 released_by, released_at, release_reason, version)
			VALUES
				(@HoldId, @DataSubjectIdHash, @IdType, @TenantId, @BasisV2, @CaseReference,
				 @Description, @IsActive, @ExpiresAt, @CreatedBy, @CreatedAt,
				 @ReleasedBy, @ReleasedAt, @ReleaseReason, 0)";

		// The ambient term is authoritative on the write. Stamping the hold's own TenantId would let one
		// tenant place a hold in another tenant's partition — or, by leaving it null, a global hold that
		// blocks every other tenant's erasures. Creating a genuinely global hold is an estate-level
		// operation, not a tenant-facing one, and is not reachable through this path once a tenant is
		// ambient.
		var tenant = AmbientScope;

		await using var connection = new NpgsqlConnection(_options.ConnectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		// PLACED UNDER THE ORDERING LOCK, exclusively, and committed with it. An erasure's decision to destroy a
		// key takes the same lock in shared mode around its own read of this table, so this placement waits for
		// any decision already in flight and every decision that starts afterwards sees the hold. Without the
		// lock a placement could commit between a decision's hold read and the decision's commit, and the key
		// would be destroyed under a hold that was already on file.
		await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
		var waited = _holdOrdering is not null
			&& await _holdOrdering
				.TakeExclusiveAsync(connection, transaction, _options.CommandTimeoutSeconds, cancellationToken)
				.ConfigureAwait(false);

		try
		{
			_ = await connection.ExecuteAsync(new CommandDefinition(sql, new
			{
				hold.HoldId,
				hold.DataSubjectIdHash,
				IdType = hold.IdType.HasValue ? (int?)hold.IdType.Value : null,
				TenantId = KeyedTenantPartition.FromStoredValue(
				_requireTenant ? tenant.TenantId : hold.TenantId).TenantId,
				BasisV2 = (int)hold.Basis,
				hold.CaseReference,
				hold.Description,
				hold.IsActive,
				hold.ExpiresAt,
				hold.CreatedBy,
				hold.CreatedAt,
				hold.ReleasedBy,
				hold.ReleasedAt,
				hold.ReleaseReason
			}, transaction, cancellationToken: cancellationToken, commandTimeout: _options.CommandTimeoutSeconds)).ConfigureAwait(false);

			await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
		}
		catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
		{
			// Save-not-upsert, same as every other implementation: a re-used HoldId is a caller error and
			// must surface as InvalidOperationException rather than a provider-specific exception. This path
			// had NO conformance coverage — the kit is bound only by the SQL Server and in-memory stores —
			// so the divergence was invisible rather than absent.
			throw DuplicateLegalHoldException.ForHoldId(hold.HoldId, ex);
		}

		LogSavedHold(hold.HoldId, hold.CaseReference);

		if (waited)
		{
			LogHoldWriteWaitedForOrderingLock(hold.HoldId);
		}
	}

	/// <inheritdoc />
	public async Task<LegalHold?> GetHoldAsync(
		Guid holdId,
		CancellationToken cancellationToken)
	{
		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		var tenant = AmbientScope;

		var sql = $@"
			SELECT hold_id, data_subject_id_hash, id_type, tenant_id, basis_v2, case_reference,
				   description, is_active, expires_at, created_by, created_at,
				   released_by, released_at, release_reason, version
			FROM {_options.FullTableName}
			WHERE hold_id = @HoldId{TenantPredicate("tenant_id")}";

		await using var connection = new NpgsqlConnection(_options.ConnectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		var row = await connection.QuerySingleOrDefaultAsync<LegalHoldRow>(
				new CommandDefinition(sql, new { HoldId = holdId, AmbientTenantId = tenant.TenantId, UntenantedTenantId = TenantScope.UntenantedSentinel }, cancellationToken: cancellationToken, commandTimeout: _options.CommandTimeoutSeconds))
			.ConfigureAwait(false);

		return row?.ToLegalHold();
	}

	/// <inheritdoc />
	public async Task<bool> UpdateHoldAsync(
		LegalHold hold,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(hold);
		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		// Scoped on BOTH sides: the row must already belong to this tenant to be matched, and the value
		// written back is the ambient term, so an update can neither reach nor re-home another tenant's hold.
		var tenant = AmbientScope;

		// COMPARE-AND-SET, and the comparison is a term of the UPDATE rather than a SELECT that precedes it.
		// Reading the version first and comparing it in C# would leave the same window this predicate closes:
		// a writer landing between that read and this statement would be overwritten, and a hold released
		// against an expiry somebody had just extended is the loss this method exists to prevent.
		var sql = $@"
			UPDATE {_options.FullTableName}
			SET data_subject_id_hash = @DataSubjectIdHash,
				id_type = @IdType,
				tenant_id = @TenantId,
				basis_v2 = @BasisV2,
				case_reference = @CaseReference,
				description = @Description,
				is_active = @IsActive,
				expires_at = @ExpiresAt,
				released_by = @ReleasedBy,
				released_at = @ReleasedAt,
				release_reason = @ReleaseReason,
				version = version + 1
			WHERE hold_id = @HoldId AND version = @ExpectedVersion{TenantOwnershipPredicate("tenant_id")}";

		await using var connection = new NpgsqlConnection(_options.ConnectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		// UNDER THE SAME LOCK AS A PLACEMENT, because an update can do everything a placement does: it writes
		// the active flag and the expiry, so it can put a released hold back in force or extend one that has
		// lapsed. Either is a hold coming into force, and a key decision in flight must not miss it. A release
		// takes the lock too; it gains nothing from it and waiting for the decisions in flight costs it nothing.
		await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
		var waited = _holdOrdering is not null
			&& await _holdOrdering
				.TakeExclusiveAsync(connection, transaction, _options.CommandTimeoutSeconds, cancellationToken)
				.ConfigureAwait(false);

		var affected = await connection.ExecuteAsync(new CommandDefinition(sql, new
		{
			hold.HoldId,
			hold.DataSubjectIdHash,
			IdType = hold.IdType.HasValue ? (int?)hold.IdType.Value : null,
			TenantId = KeyedTenantPartition.FromStoredValue(
				_requireTenant ? tenant.TenantId : hold.TenantId).TenantId,
			AmbientTenantId = tenant.TenantId,
			ExpectedVersion = hold.Version,
			BasisV2 = (int)hold.Basis,
			hold.CaseReference,
			hold.Description,
			hold.IsActive,
			hold.ExpiresAt,
			hold.ReleasedBy,
			hold.ReleasedAt,
			hold.ReleaseReason
		}, transaction, cancellationToken: cancellationToken, commandTimeout: _options.CommandTimeoutSeconds)).ConfigureAwait(false);

		await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

		if (waited && hold.IsActive)
		{
			LogHoldWriteWaitedForOrderingLock(hold.HoldId);
		}

		if (affected > 0)
		{
			return true;
		}

		// Zero rows conflates three conditions -- absent, another tenant's, and moved under us -- and the
		// caller must tell them apart, because only the last one means "your premise expired, re-decide".
		// One extra round trip, and only on the path that already failed.
		var storedVersion = await connection.QuerySingleOrDefaultAsync<int?>(
			new CommandDefinition(
				$@"SELECT version FROM {_options.FullTableName}
				   WHERE hold_id = @HoldId{TenantOwnershipPredicate("tenant_id")}",
				new { hold.HoldId, AmbientTenantId = tenant.TenantId },
				cancellationToken: cancellationToken,
				commandTimeout: _options.CommandTimeoutSeconds)).ConfigureAwait(false);

		if (storedVersion is null)
		{
			return false;
		}

		throw LegalHoldConcurrencyException.ForHold(hold.HoldId, hold.Version, storedVersion.Value);
	}

	/// <inheritdoc />
	public object? GetService(Type serviceType)
	{
		ArgumentNullException.ThrowIfNull(serviceType);

		if (serviceType == typeof(ILegalHoldQueryStore))
		{
			return this;
		}

		// THE LOCK ITSELF is what answers. Every hold this store writes is taken under it, and it exists only
		// for a connection that names its database, so the capability cannot be presented without the lock.
		if (serviceType == typeof(IErasureHoldOrdering))
		{
			return _holdOrdering;
		}

		return null;
	}

	/// <inheritdoc />
	public async Task<IReadOnlyList<LegalHold>> GetActiveHoldsForDataSubjectAsync(
		string dataSubjectIdHash,
		string? tenantId,
		DateTimeOffset asOf,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(dataSubjectIdHash);
		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		// This branch WAS the leak: with no tenantId the query carried no tenant term at all and returned
		// every tenant's holds for that data subject. The ambient term is now unconditional under
		// multi-tenancy and the caller's argument is appended to it, so the argument can only narrow.
		var tenant = AmbientScope;

		// The caller's argument NARROWS the ambient set to their own tenant plus the holds that belong to
		// no tenant. It is the same disjunction the ambient term uses, and for the same reason: a global
		// hold blocks this tenant's erasures, so dropping it from their view does not fail safe.
		// An empty string is not a tenant identifier (the untenanted partition is the sentinel value,
		// never ""), so it means "no caller tenant supplied" and leaves the ambient term alone -- the
		// same reading the sibling query methods and the in-memory store use. Treating "" as a tenant
		// to match against would make this one method return only untenanted holds where the others
		// return the caller's own.
		var callerPredicate = !string.IsNullOrEmpty(tenantId)
			? $" AND {TenantMatchClause("tenant_id", "@TenantId")}"
			: string.Empty;

		var sql = $@"
			SELECT hold_id, data_subject_id_hash, id_type, tenant_id, basis_v2, case_reference,
				   description, is_active, expires_at, created_by, created_at,
				   released_by, released_at, release_reason, version
			FROM {_options.FullTableName}
			WHERE data_subject_id_hash = @DataSubjectIdHash
			  AND is_active = TRUE
			  AND {NotLapsedClause}{TenantPredicate("tenant_id")}{callerPredicate}
			ORDER BY created_at DESC";

		await using var connection = new NpgsqlConnection(_options.ConnectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		var rows = await connection.QueryAsync<LegalHoldRow>(
			new CommandDefinition(sql, new { DataSubjectIdHash = dataSubjectIdHash, TenantId = tenantId, AmbientTenantId = tenant.TenantId, UntenantedTenantId = TenantScope.UntenantedSentinel, AsOf = asOf },
				cancellationToken: cancellationToken, commandTimeout: _options.CommandTimeoutSeconds)).ConfigureAwait(false);

		return rows.Select(r => r.ToLegalHold()).ToList();
	}

	/// <inheritdoc />
	public async Task<IReadOnlyList<LegalHold>> GetActiveHoldsForTenantAsync(
		string tenantId,
		DateTimeOffset asOf,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		// The caller names a tenant, but the ambient term is still applied on top: asking for another
		// tenant's holds now intersects to the empty set instead of returning them.
		//
		// The caller's own term admits the holds that belong to NO tenant, for the same reason the
		// ambient one does. This surface answers "which active holds are in force for this tenant",
		// and its caller is the erasure gate: a global preservation order is in force for every
		// tenant, and it carries no data subject, so the subject-scoped query cannot return it either.
		// A bare equality here therefore left a scoped erasure check seeing no global hold at all, and
		// the deletion it should have blocked is irreversible.
		var tenant = AmbientScope;

		var sql = $@"
			SELECT hold_id, data_subject_id_hash, id_type, tenant_id, basis_v2, case_reference,
				   description, is_active, expires_at, created_by, created_at,
				   released_by, released_at, release_reason, version
			FROM {_options.FullTableName}
			WHERE {TenantMatchClause("tenant_id", "@TenantId")}
			  AND is_active = TRUE
			  AND {NotLapsedClause}{TenantPredicate("tenant_id")}
			ORDER BY created_at DESC";

		await using var connection = new NpgsqlConnection(_options.ConnectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		var rows = await connection.QueryAsync<LegalHoldRow>(
			new CommandDefinition(sql, new { TenantId = tenantId, AmbientTenantId = tenant.TenantId, UntenantedTenantId = TenantScope.UntenantedSentinel, AsOf = asOf },
				cancellationToken: cancellationToken, commandTimeout: _options.CommandTimeoutSeconds)).ConfigureAwait(false);

		return rows.Select(r => r.ToLegalHold()).ToList();
	}

	/// <inheritdoc />
	public async Task<IReadOnlyList<LegalHold>> ListActiveHoldsAsync(
		string? tenantId,
		DateTimeOffset asOf,
		CancellationToken cancellationToken)
	{
		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		var whereClauses = new List<string> { "is_active = TRUE", NotLapsedClause };
		var parameters = new DynamicParameters();
		parameters.Add("AsOf", asOf);

		// The ambient term is added FIRST and unconditionally under multi-tenancy, so it is a floor rather
		// than an alternative. The caller's own tenantId is then ANDed onto it below: two equality terms can
		// only intersect, so asking for another tenant yields the empty set instead of that tenant's holds,
		// and omitting the argument no longer removes the predicate.
		var tenant = AmbientScope;
		if (_requireTenant)
		{
			whereClauses.Add(TenantMatchClause("tenant_id"));
			parameters.Add("AmbientTenantId", tenant.TenantId);
			parameters.Add("UntenantedTenantId", TenantScope.UntenantedSentinel);
		}

		if (!string.IsNullOrEmpty(tenantId))
		{
			// Same disjunction as the ambient term: the caller narrows to their own tenant PLUS the
			// holds that belong to no tenant. A bare equality here dropped every global preservation
			// order from a scoped caller's view, which does not fail safe on a control that blocks
			// an irreversible deletion.
			whereClauses.Add(TenantMatchClause("tenant_id", "@TenantId"));
			parameters.Add("TenantId", tenantId);
			parameters.Add("UntenantedTenantId", TenantScope.UntenantedSentinel);
		}

		var whereClause = string.Join(" AND ", whereClauses);

		var sql = $@"
			SELECT hold_id, data_subject_id_hash, id_type, tenant_id, basis_v2, case_reference,
				   description, is_active, expires_at, created_by, created_at,
				   released_by, released_at, release_reason, version
			FROM {_options.FullTableName}
			WHERE {whereClause}
			ORDER BY created_at DESC";

		await using var connection = new NpgsqlConnection(_options.ConnectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		var rows = await connection.QueryAsync<LegalHoldRow>(
			new CommandDefinition(sql, parameters, cancellationToken: cancellationToken, commandTimeout: _options.CommandTimeoutSeconds)).ConfigureAwait(false);

		return rows.Select(r => r.ToLegalHold()).ToList();
	}

	/// <inheritdoc />
	public async Task<IReadOnlyList<LegalHold>> ListAllHoldsAsync(
		string? tenantId,
		DateTimeOffset? fromDate,
		DateTimeOffset? toDate,
		CancellationToken cancellationToken)
	{
		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		var whereClauses = new List<string>();
		var parameters = new DynamicParameters();

		// Ambient first, caller's argument ANDed onto it — the caller can only narrow, never widen.
		var tenant = AmbientScope;
		if (_requireTenant)
		{
			whereClauses.Add(TenantMatchClause("tenant_id"));
			parameters.Add("AmbientTenantId", tenant.TenantId);
			parameters.Add("UntenantedTenantId", TenantScope.UntenantedSentinel);
		}

		if (!string.IsNullOrEmpty(tenantId))
		{
			// Same disjunction as the ambient term: the caller narrows to their own tenant PLUS the
			// holds that belong to no tenant. A bare equality here dropped every global preservation
			// order from a scoped caller's view, which does not fail safe on a control that blocks
			// an irreversible deletion.
			whereClauses.Add(TenantMatchClause("tenant_id", "@TenantId"));
			parameters.Add("TenantId", tenantId);
			parameters.Add("UntenantedTenantId", TenantScope.UntenantedSentinel);
		}

		if (fromDate.HasValue)
		{
			whereClauses.Add("created_at >= @FromDate");
			parameters.Add("FromDate", fromDate.Value);
		}

		if (toDate.HasValue)
		{
			whereClauses.Add("created_at <= @ToDate");
			parameters.Add("ToDate", toDate.Value);
		}

		var whereClause = whereClauses.Count > 0
			? "WHERE " + string.Join(" AND ", whereClauses)
			: string.Empty;

		var sql = $@"
			SELECT hold_id, data_subject_id_hash, id_type, tenant_id, basis_v2, case_reference,
				   description, is_active, expires_at, created_by, created_at,
				   released_by, released_at, release_reason, version
			FROM {_options.FullTableName}
			{whereClause}
			ORDER BY created_at DESC";

		await using var connection = new NpgsqlConnection(_options.ConnectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		var rows = await connection.QueryAsync<LegalHoldRow>(
			new CommandDefinition(sql, parameters, cancellationToken: cancellationToken, commandTimeout: _options.CommandTimeoutSeconds)).ConfigureAwait(false);

		return rows.Select(r => r.ToLegalHold()).ToList();
	}

	/// <inheritdoc />
	/// <remarks>
	/// ESTATE-WIDE BY DESIGN. The hold-expiry sweep runs from a background service with no ambient tenant
	/// and must retire every tenant's lapsed holds in one pass; scoping it would leave every tenant but one
	/// under holds that should have expired, blocking their erasures indefinitely. Each row carries its own
	/// tenant, and the surface is reachable only through <see cref="ILegalHoldQueryStore"/>.
	/// </remarks>
	public async Task<IReadOnlyList<LegalHold>> GetExpiredHoldsAsync(
		CancellationToken cancellationToken)
	{
		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		var sql = $@"
			SELECT hold_id, data_subject_id_hash, id_type, tenant_id, basis_v2, case_reference,
				   description, is_active, expires_at, created_by, created_at,
				   released_by, released_at, release_reason, version
			FROM {_options.FullTableName}
			WHERE is_active = TRUE
			  AND expires_at IS NOT NULL
			  AND expires_at <= @Now
			ORDER BY expires_at";

		await using var connection = new NpgsqlConnection(_options.ConnectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		var rows = await connection.QueryAsync<LegalHoldRow>(
			new CommandDefinition(sql, new { Now = _timeProvider.GetUtcNow() },
				cancellationToken: cancellationToken, commandTimeout: _options.CommandTimeoutSeconds)).ConfigureAwait(false);

		return rows.Select(r => r.ToLegalHold()).ToList();
	}

	[LoggerMessage(LogLevel.Warning,
		"Legal hold {HoldId} waited for the lock that orders hold writes against key destruction decisions: a key "
		+ "destruction decision, or another hold write, was open in this database when the hold was written. "
		+ "A key whose destruction was decided before this hold came into force may already be destroyed or "
		+ "scheduled for destruction; the erasure request's status names every key it acted on.")]
	private partial void LogHoldWriteWaitedForOrderingLock(Guid holdId);
	[LoggerMessage(LogLevel.Debug, "Saved legal hold {HoldId} for case {CaseReference}")]
	private partial void LogSavedHold(Guid holdId, string caseReference);

	[LoggerMessage(LogLevel.Debug, "Ensured Postgres legal hold schema and tables exist")]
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

			// CREATE TABLE IF NOT EXISTS guards on table EXISTENCE, so a database provisioned before a
			// column was added creates nothing and reports success -- the table is there, it is simply
			// the wrong shape. Without this, that database initializes cleanly on the auto-create path and
			// fails later on first use with a raw undefined_column far from its cause. The verify-disabled
			// path below already runs this same check; the auto-create path needs it just as much.
			await VerifySchemaExistsAsync(cancellationToken).ConfigureAwait(false);
		}
		else
		{
			await VerifySchemaExistsAsync(cancellationToken).ConfigureAwait(false);
		}
	}

	/// <summary>
	/// Confirms the required tables exist when automatic provisioning is disabled.
	/// </summary>
	/// <remarks>
	/// Initialization must never complete without either creating the schema or verifying it. Marking the store
	/// initialized after doing neither would defer the failure to the first query, where it surfaces as a raw
	/// provider error far from its cause. This method is the verification half of that guarantee.
	/// </remarks>
	/// <exception cref="InvalidOperationException">A required table is absent, or exists with a stale column set.</exception>
	private async Task VerifySchemaExistsAsync(CancellationToken cancellationToken)
	{
		// Reading the COLUMN catalogue rather than the table catalogue is the whole point of this method.
		// A probe that asks only whether the table exists reports healthy on precisely the database that is
		// broken: one provisioned before a column was added, where the table is present and the wrong shape.
		// The consumer then gets a dead store plus a check that told them it was fine, and the real failure
		// arrives later as a raw undefined_column far from its cause. Automatic schema creation does not
		// repair that database either -- CREATE TABLE IF NOT EXISTS only creates tables that are absent.
		//
		// Resolved through to_regclass rather than by splitting the configured name: the option already
		// carries a qualified identifier and to_regclass parses it the way the statements do. attnum > 0
		// excludes system columns; NOT attisdropped excludes columns dropped but not yet vacuumed, which
		// still occupy a pg_attribute row and would otherwise read as present.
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
					$"Either create the schema out of band, or set {nameof(PostgresLegalHoldStoreOptions)}."
					+ $"{nameof(PostgresLegalHoldStoreOptions.AutoCreateSchema)} to true to provision it on startup.");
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
					+ "that path only creates tables that are absent. WE SHIP NO ALTER SCRIPT for this: the "
					+ "create scripts already declare these columns, so a freshly provisioned database is "
					+ "correct and only a pre-existing one reaches this. Either re-provision from the shipped "
					+ "create script, or add the listed column(s) by hand with a NOT NULL default matching a "
					+ "never-updated row. Then restart.");
			}
		}
	}

	/// <summary>
	/// Gets the columns every statement this store issues binds, per table.
	/// </summary>
	/// <remarks>
	/// Kept beside the statements it mirrors: a column added to the INSERT above without a line here is a
	/// column the verification stops covering, which returns this check to the existence-only behaviour it
	/// exists to replace. Compared with <see cref="StringComparer.Ordinal"/> because PostgreSQL folds unquoted
	/// identifiers to lower case and stores them that way, so these are written as the catalogue holds them
	/// rather than relying on a case-insensitive match to paper over a mismatch.
	/// </remarks>
	private IEnumerable<(string TableName, string[] RequiredColumns)> RequiredSchema =>
	[
		(_options.FullTableName,
		[
			"hold_id", "data_subject_id_hash", "id_type", "tenant_id", "basis_v2", "case_reference",
			"description", "is_active", "expires_at", "created_by", "created_at",
			"released_by", "released_at", "release_reason", "version",
		]),
	];

	private async Task CreateSchemaIfNotExistsAsync(CancellationToken cancellationToken)
	{
		var createSchemaSql = $@"CREATE SCHEMA IF NOT EXISTS ""{_options.SchemaName}""";

		var createTableSql = $@"
			CREATE TABLE IF NOT EXISTS {_options.FullTableName} (
				hold_id UUID NOT NULL PRIMARY KEY,
				data_subject_id_hash VARCHAR(128) NULL,
				id_type INT NULL,
				-- The DEFAULT is part of the contract, not a convenience: a writer that omits the tenant
				-- entirely must land the reserved sentinel rather than fail. This auto-create path and the
				-- shipped 001_CreateComplianceSchema.sql must agree, because both guard on table existence
				-- and whichever runs first silently wins -- so a disagreement here hands two consumers of
				-- the same package different schemas, and the one provisioned by this path gets a not-null
				-- violation where the other gets the sentinel.
				tenant_id VARCHAR(64) COLLATE ""C"" NOT NULL DEFAULT '__untenanted__',
				basis_v2 INT NOT NULL,
				case_reference VARCHAR(256) NOT NULL,
				description VARCHAR(2000) NOT NULL,
				is_active BOOLEAN NOT NULL DEFAULT TRUE,
				expires_at TIMESTAMPTZ NULL,
				created_by VARCHAR(256) NOT NULL,
				created_at TIMESTAMPTZ NOT NULL,
				released_by VARCHAR(256) NULL,
				released_at TIMESTAMPTZ NULL,
				release_reason VARCHAR(1000) NULL,
				version INT NOT NULL DEFAULT 0
			)";

		var createIndexesSql = $@"
			CREATE INDEX IF NOT EXISTS ix_{_options.TableName}_subject
				ON {_options.FullTableName} (data_subject_id_hash, is_active);
			CREATE INDEX IF NOT EXISTS ix_{_options.TableName}_tenant
				ON {_options.FullTableName} (tenant_id, is_active);
			CREATE INDEX IF NOT EXISTS ix_{_options.TableName}_expires
				ON {_options.FullTableName} (is_active, expires_at)
				WHERE is_active = TRUE AND expires_at IS NOT NULL";

		await using var connection = new NpgsqlConnection(_options.ConnectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		_ = await connection.ExecuteAsync(new CommandDefinition(createSchemaSql, cancellationToken: cancellationToken, commandTimeout: _options.CommandTimeoutSeconds))
			.ConfigureAwait(false);
		_ = await connection.ExecuteAsync(new CommandDefinition(createTableSql, cancellationToken: cancellationToken, commandTimeout: _options.CommandTimeoutSeconds))
			.ConfigureAwait(false);
		_ = await connection.ExecuteAsync(new CommandDefinition(createIndexesSql, cancellationToken: cancellationToken, commandTimeout: _options.CommandTimeoutSeconds))
			.ConfigureAwait(false);

		LogSchemaEnsured();
	}

	[SuppressMessage("Performance", "CA1812:Avoid uninstantiated internal classes", Justification = "Dapper materializes this type.")]
	private sealed class LegalHoldRow
	{
		// ReSharper disable InconsistentNaming - Column names use snake_case
		public Guid hold_id { get; init; }
		public string? data_subject_id_hash { get; init; }
		public int? id_type { get; init; }
		public string? tenant_id { get; init; }
		public int basis_v2 { get; init; }
		public string case_reference { get; init; } = string.Empty;
		public string description { get; init; } = string.Empty;
		public bool is_active { get; init; }
		public DateTimeOffset? expires_at { get; init; }
		public string created_by { get; init; } = string.Empty;
		public DateTimeOffset created_at { get; init; }
		public string? released_by { get; init; }
		public DateTimeOffset? released_at { get; init; }
		public string? release_reason { get; init; }
		public int version { get; init; }
		// ReSharper restore InconsistentNaming

		public LegalHold ToLegalHold() => new()
		{
			HoldId = hold_id,
			DataSubjectIdHash = data_subject_id_hash,
			IdType = id_type.HasValue ? (DataSubjectIdType)id_type.Value : null,
			TenantId = tenant_id,
			Basis = (LegalHoldBasis)basis_v2,
			CaseReference = case_reference,
			Description = description,
			IsActive = is_active,
			ExpiresAt = expires_at,
			CreatedBy = created_by,
			CreatedAt = created_at,
			ReleasedBy = released_by,
			ReleasedAt = released_at,
			ReleaseReason = release_reason,
			Version = version
		};
	}
}
