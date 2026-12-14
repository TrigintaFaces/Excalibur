// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

// ddl-migration: provisioning-only {_options.FullRequestsTableName} - Earlier alpha tenant identity and partition schemas require fresh provisioning; preserve the earlier schema separately.
// ddl-migration: provisioning-only {_options.FullDestroyedKeysTableName} - Earlier alpha ledger identities require a new schema; no record is deleted or backfilled.
// ddl-migration: provisioning-only {_options.FullMintedKeysTableName} - Earlier prerelease mint-ledger identity and intent schemas require a new dedicated schema; retain the earlier schema and destruction evidence, with no in-place backfill.

using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Transactions;

using Dapper;

using Excalibur.Compliance.Erasure;
using Excalibur.Dispatch;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using Npgsql;

namespace Excalibur.Compliance.Postgres.Erasure;

/// <summary>
/// Postgres implementation of <see cref="IErasureStore"/> using Dapper.
/// </summary>
/// <remarks>
/// This store provides:
/// <list type="bullet">
/// <item>Secure storage of erasure requests with hashed data subject IDs</item>
/// <item>Compliance certificate persistence for audit trails</item>
/// <item>Support for GDPR 30-day deadline tracking</item>
/// <item>7-year certificate retention for regulatory compliance</item>
/// </list>
/// </remarks>
[System.Diagnostics.CodeAnalysis.SuppressMessage(
	"Maintainability",
	"CA1506:AvoidExcessiveClassCoupling",
	Justification =
		"This store implements eight contracts, and the claim fence added the three custody result types "
		+ "plus two single-statement verdict readers, taking it from 94 referenced types to 99 against a "
		+ "threshold of 96. The threshold is a smell and the fence is a correctness invariant: without it "
		+ "two executors each write a signed erasure certificate over coverage neither established, which "
		+ "a regulated consumer hands to an auditor. Naming the trade rather than hiding it -- the "
		+ "coupling is real and is tracked as debt. Splitting the store along its eight interfaces is the "
		+ "fix, and it is not a change to make in the same commit as a fence.")]
public sealed partial class PostgresErasureStore
	: IErasureStore, IErasureCertificateStore, IErasureQueryStore, IErasureBackgroundQueryStore, IErasureSchemaValidator,
		IKeyDestructionLedger, IKeyMintLedger, IErasureSubjectSealStore, IDataSubjectTokenFingerprintLedger, IHoldOrderedKeyDestructionStore,
		IDisposable
{
	private readonly PostgresErasureStoreOptions _options;

	// The lock each key decision is taken under. Null when the connection string does not name its database,
	// in which case this store presents no hold ordering at all.
	private readonly PostgresErasureHoldOrdering? _holdOrdering;
	private readonly IDataSubjectHasher _dataSubjectHasher;
	private readonly ILogger<PostgresErasureStore> _logger;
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
	/// got no predicate at all and a caller who passed another tenant's identifier got that tenant's rows.
	/// With the term derived here instead of from the argument, there is no per-call-site opportunity to
	/// omit it, and a caller-supplied identifier can only ever be <em>added</em> to this one — narrowing
	/// the result, never widening it.
	/// </para>
	/// <para>
	/// Deployment mode decides the shape. A deployment that has not opted into multi-tenancy resolves
	/// no predicate and no bound parameter, and rows keep whatever tenant
	/// value the caller supplied — byte-identical to the single-tenant behaviour, so no stored row becomes
	/// unreachable. A multi-tenant deployment resolves a scoped term that rides every tenant-facing path.
	/// Mode is "did the consumer opt in", read from <see cref="TenantContextOptions.RequireTenant"/>, and
	/// deliberately not "is an <see cref="ITenantContext"/> present" — the framework always registers a
	/// single-tenant default, so presence would make every deployment look multi-tenant.
	/// </para>
	/// <para>
	/// Multi-tenancy active with no resolved tenant fails closed: it throws rather than reaching a
	/// predicate-less statement. A missing context is the same failure and is stated as such, because
	/// degrading it to an unscoped read would emit no predicate at all — the exact
	/// cross-tenant read this property exists to remove.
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
	/// Initializes a new instance of the <see cref="PostgresErasureStore"/> class on the system clock.
	/// </summary>
	/// <param name="options">See the overload that takes a <see cref="TimeProvider"/>.</param>
	/// <param name="dataSubjectHasher">See the overload that takes a <see cref="TimeProvider"/>.</param>
	/// <param name="logger">See the overload that takes a <see cref="TimeProvider"/>.</param>
	/// <param name="tenantContext">See the overload that takes a <see cref="TimeProvider"/>.</param>
	/// <param name="tenantContextOptions">See the overload that takes a <see cref="TimeProvider"/>.</param>
	public PostgresErasureStore(
		IOptions<PostgresErasureStoreOptions> options,
		IDataSubjectHasher dataSubjectHasher,
		ILogger<PostgresErasureStore> logger,
		ITenantContext tenantContext,
		IOptions<TenantContextOptions> tenantContextOptions)
		: this(options, dataSubjectHasher, logger, tenantContext, tenantContextOptions, TimeProvider.System)
	{
	}

	/// <summary>
	/// Initializes a new instance of the <see cref="PostgresErasureStore"/> class.
	/// </summary>
	/// <param name="options">The configuration options.</param>
	/// <param name="dataSubjectHasher">The keyed hasher used to pseudonymize data-subject identifiers.</param>
	/// <param name="logger">The logger instance.</param>
	/// <param name="tenantContext">
	/// Ambient tenant context. Under multi-tenancy every tenant-facing statement carries the resolved
	/// tenant, and the write path stamps it rather than the value on the incoming request, so one tenant
	/// cannot file a request into another tenant's partition. The estate-wide background surfaces
	/// (<c>GetScheduledRequestsAsync</c>, <c>CleanupExpiredCertificatesAsync</c>) are deliberately
	/// unscoped and documented as such at their call sites.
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
	/// The clock every process-side instant this store writes or compares is read from. Claim lapses are
	/// still decided by the database clock.
	/// </param>
	public PostgresErasureStore(
		IOptions<PostgresErasureStoreOptions> options,
		IDataSubjectHasher dataSubjectHasher,
		ILogger<PostgresErasureStore> logger,
		ITenantContext tenantContext,
		IOptions<TenantContextOptions> tenantContextOptions,
		TimeProvider timeProvider)
	{
		_timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
		_options = options?.Value ?? throw new ArgumentNullException(nameof(options));
		_holdOrdering = PostgresErasureHoldOrdering.TryCreate(_options.ConnectionString);
		_dataSubjectHasher = dataSubjectHasher ?? throw new ArgumentNullException(nameof(dataSubjectHasher));
		_logger = logger ?? throw new ArgumentNullException(nameof(logger));
		_tenantContext = tenantContext ?? throw new ArgumentNullException(nameof(tenantContext));
		_requireTenant = (tenantContextOptions ?? throw new ArgumentNullException(nameof(tenantContextOptions)))
			.Value.RequireTenant;

		_options.Validate();
	}

	/// <inheritdoc />
	public async Task SaveRequestAsync(
		ErasureRequest request,
		DateTimeOffset scheduledExecutionTime,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(request);
		var tenant = AmbientScope;
		var owner = ErasureRequestOwner.Resolve(_requireTenant, tenant, request, _tenantContext);

		// THE PARTITION IS THE SECOND FACT, decided here and persisted, from whether multi-tenancy is
		// configured rather than from the shape of the tenant term -- so a tenant named like the
		// single-tenant default is harmless. Deciding it at filing time keeps a certificate reproducible
		// if the deployment is reconfigured before the request executes.
		var partition = _requireTenant
			? KeyedTenantPartition.FromContext(_tenantContext)
			: KeyedTenantPartition.Untenanted;
		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		var sql = $@"
			INSERT INTO {_options.FullRequestsTableName}
				(request_id, data_subject_id_hash, id_type, tenant_id, tenant_partition, scope, legal_basis_v2,
				 external_reference, requested_by, requested_at, scheduled_execution_at,
				 status, data_categories, created_at, updated_at)
			VALUES
				(@RequestId, @DataSubjectIdHash, @IdType, @TenantId, @TenantPartition, @Scope, @LegalBasisV2,
				 @ExternalReference, @RequestedBy, @RequestedAt, @ScheduledExecutionAt,
				 @Status, @DataCategories::jsonb, @CreatedAt, @UpdatedAt)";

		// The ambient term is authoritative on the write. Stamping the request's own TenantId would let a
		// caller file a request into another tenant's partition — and, because every scoped read matches on
		// the ambient term, that row would then be readable only by the tenant it was planted on.


		await using var connection = new NpgsqlConnection(_options.ConnectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		var now = _timeProvider.GetUtcNow();
		try
		{
			_ = await connection.ExecuteAsync(new CommandDefinition(sql, new
		{
			request.RequestId,
			DataSubjectIdHash = HashDataSubjectId(request.DataSubjectId),
			IdType = (int)request.IdType,
			TenantId = owner,
			TenantPartition = partition.TenantId,
			Scope = (int)request.Scope,
			LegalBasisV2 = (int)request.LegalBasis,
			request.ExternalReference,
			request.RequestedBy,
			request.RequestedAt,
			ScheduledExecutionAt = scheduledExecutionTime,
			Status = (int)ErasureRequestStatus.Scheduled,
			DataCategories = request.DataCategories is not null
				? JsonSerializer.Serialize(
					request.DataCategories,
					PostgresComplianceJsonContext.Default.IReadOnlyListString)
				: null,
			CreatedAt = now,
			UpdatedAt = now
		}, cancellationToken: cancellationToken, commandTimeout: _options.CommandTimeoutSeconds)).ConfigureAwait(false);
		}
		catch (PostgresException ex) when (IsUniqueViolation(ex))
		{
			// This method inserts; it does not upsert. A caller that re-files an existing request id is
			// making a mistake, and the raw provider type is the wrong way to tell them: it forces every
			// consumer to reference Npgsql and to know its error codes just to handle a condition the
			// abstraction already defines. The filter is narrow on purpose - only a unique violation is
			// translated, so a connection failure, a timeout or a constraint we did not anticipate still
			// surfaces unchanged rather than being reported as a duplicate.
			//
			// The type is specific for the same reason the filter is narrow. InvalidOperationException is
			// also what an unprovisioned schema and an unresolved tenant would surface as, so a caller
			// branching on the base type would read those as "already on file" and never re-file a request
			// that was never stored.
			throw DuplicateErasureRequestException.ForRequestId(request.RequestId, ex);
		}

		LogSavedRequest(request.RequestId, scheduledExecutionTime);
	}

	/// <inheritdoc />
	public async Task<ErasureStatus?> GetStatusAsync(
		Guid requestId,
		CancellationToken cancellationToken)
	{
		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		var tenant = AmbientScope;
		var tenantPredicate = _requireTenant ? " AND tenant_id = @AmbientTenantId" : string.Empty;

		var sql = $@"
			SELECT request_id, data_subject_id_hash, id_type, tenant_id, tenant_partition, scope, legal_basis_v2,
				   external_reference, requested_by, requested_at, scheduled_execution_at,
				   executed_at, completed_at, cancelled_at, cancellation_reason, cancelled_by,
				   status, keys_deleted, records_affected, certificate_id, error_message, updated_at,
				   handle_outcomes::text AS handle_outcomes
			FROM {_options.FullRequestsTableName}
			WHERE request_id = @RequestId{tenantPredicate}";

		await using var connection = new NpgsqlConnection(_options.ConnectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		var row = await connection.QuerySingleOrDefaultAsync<ErasureRequestRow>(
				new CommandDefinition(sql, new { RequestId = requestId, AmbientTenantId = tenant.TenantId }, cancellationToken: cancellationToken, commandTimeout: _options.CommandTimeoutSeconds))
			.ConfigureAwait(false);

		if (row is null)
		{
			return null;
		}

		// Read only after the request itself resolved in this tenant, so the handles cannot be returned for a
		// request the caller is not entitled to see. No tenant predicate is needed here for the same reason:
		// the rows are reachable only through a request id that already passed the check above.
		var destroyedHandles = await connection.QueryAsync<string>(new CommandDefinition(
			$"SELECT key_handle FROM {_options.FullDestroyedKeysTableName} WHERE request_id = @RequestId",
			new { RequestId = requestId },
			cancellationToken: cancellationToken,
			commandTimeout: _options.CommandTimeoutSeconds)).ConfigureAwait(false);

		return row.ToStatus() with { DestroyedKeyHandles = [.. destroyedHandles] };
	}

	/// <inheritdoc />
	public async Task<ErasureJournalWriteOutcome> StageKeyDestructionAsync(
		Guid requestId,
		string keyHandle,
		string keyGeneration,
		string claimIdentity,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrEmpty(keyHandle);
		ArgumentException.ThrowIfNullOrEmpty(keyGeneration);
		ArgumentException.ThrowIfNullOrWhiteSpace(claimIdentity);

		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		await using var connection = new NpgsqlConnection(_options.ConnectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		return await StageCoreAsync(connection, null, requestId, keyHandle, keyGeneration, claimIdentity, null, cancellationToken)
			.ConfigureAwait(false);
	}

	/// <inheritdoc />
	public async Task<ErasureJournalWriteOutcome> StageKeyDestructionAsync(
		ErasureSealGrant seal,
		Guid requestId,
		string keyHandle,
		string keyGeneration,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(seal);
		ArgumentException.ThrowIfNullOrEmpty(keyHandle);
		ArgumentException.ThrowIfNullOrEmpty(keyGeneration);

		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		await using var connection = new NpgsqlConnection(_options.ConnectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		return await StageCoreAsync(
				connection, null, requestId, keyHandle, keyGeneration, seal.ClaimIdentity, seal, cancellationToken)
			.ConfigureAwait(false);
	}

	/// <summary>
	/// Writes the staged intent for the holder of the request's claim, on the caller's connection.
	/// </summary>
	/// <remarks>
	/// Shared by the plain staging and the hold-ordered one, so the fenced statement exists once and the
	/// hold-ordered path cannot drift into staging without the claim term.
	/// </remarks>
	private async Task<ErasureJournalWriteOutcome> StageCoreAsync(
		NpgsqlConnection connection,
		NpgsqlTransaction? transaction,
		Guid requestId,
		string keyHandle,
		string keyGeneration,
		string claimIdentity,
		ErasureSealGrant? seal,
		CancellationToken cancellationToken)
	{
		var tenant = AmbientScope;
		var tenantPredicate = _requireTenant ? " AND r.tenant_id = @AmbientTenantId" : string.Empty;

		// THE SEAL TERM IS IN THIS STATEMENT TOO, when the caller presents one. The staged row is the last
		// thing written before the key provider is asked to destroy the key, so an erasure whose seal another
		// erasure took over is refused here and sends nothing for destruction.
		var sealPredicate = seal is null ? string.Empty : $@"
			  AND EXISTS (SELECT 1 FROM {_options.FullSubjectSealsTableName} s{SealHeldPredicate})";

		// A SEPARATE TABLE from the ledger, and that is the load-bearing part of this design. Between this
		// INSERT and the destruction the row names LIVE material, so if the read predicate could match it a
		// live key would report as destroyed. Holding the two states in one table behind a nullable column
		// would make that a discipline -- one forgotten WHERE clause away. Two tables make it inexpressible:
		// the predicate resolves only against the ledger, and a ledger row exists only after a destruction.
		//
		// THE CLAIM TERM IS IN THIS STATEMENT, not in a read before it. The row is the commit of a decision to
		// destroy a key, so it is written only while the request still carries the caller's identity; a
		// successor that takes the request between a separate check and this write would otherwise leave a
		// superseded executor staging and then destroying.
		var sql = $@"
			INSERT INTO {_options.FullDestructionIntentsTableName} (request_id, key_handle, key_generation, staged_at)
			SELECT @RequestId, @KeyHandle, @KeyGeneration, @Now
			FROM {_options.FullRequestsTableName} r
			WHERE r.request_id = @RequestId{tenantPredicate}
			  AND r.claim_identity = @ClaimIdentity{sealPredicate}
			ON CONFLICT (request_id, key_handle, key_generation) DO NOTHING";

		var affected = await connection.ExecuteAsync(new CommandDefinition(
			sql,
			new
			{
				RequestId = requestId,
				KeyHandle = keyHandle,
				KeyGeneration = keyGeneration,
				ClaimIdentity = claimIdentity,
				Now = _timeProvider.GetUtcNow(),
				AmbientTenantId = tenant.TenantId,
				SealOwner = seal?.Owner.Value,
				SealSubject = seal?.DataSubjectIdHash,
				SealEpoch = seal?.Epoch,
			},
			transaction,
			cancellationToken: cancellationToken,
			commandTimeout: _options.CommandTimeoutSeconds)).ConfigureAwait(false);

		// A seal that is gone is its own answer, asked before the claim: the row may already be staged by this
		// claim, which would otherwise read as benign and let the destruction go ahead unsealed.
		if (affected == 0 && seal is not null
			&& !await IsSealHeldAsync(connection, transaction, seal, cancellationToken).ConfigureAwait(false))
		{
			return ErasureJournalWriteOutcome.SealLost;
		}

		// Zero rows has three causes. Already staged by this claim is benign; a claim another instance has
		// taken is a refusal the caller must stop on; no such request in this tenant is neither, and it must
		// not pass as "staged" -- the caller is about to perform an irreversible destruction believing the
		// generation is recoverable from this row.
		return affected > 0
			? ErasureJournalWriteOutcome.Applied
			: await ClassifyKeyJournalWriteAsync(
				connection,
				transaction,
				requestId,
				claimIdentity,
				"a destruction cannot be staged against it. This throws rather than returning quietly: the staged "
				+ "intent is the only copy of the generation that survives the destruction, so proceeding without "
				+ "it would leave a crashed pass with nothing to recover from.",
				cancellationToken).ConfigureAwait(false);
	}

	/// <summary>
	/// Says whose write a key journal write was: the holder of the request's claim, a caller that no longer
	/// holds it, or a caller naming a request that does not exist.
	/// </summary>
	/// <exception cref="KeyNotFoundException">No such request exists in this tenant.</exception>
	private async Task<ErasureJournalWriteOutcome> ClassifyKeyJournalWriteAsync(
		NpgsqlConnection connection,
		NpgsqlTransaction? transaction,
		Guid requestId,
		string claimIdentity,
		string consequence,
		CancellationToken cancellationToken)
	{
		var tenant = AmbientScope;
		var tenantPredicate = _requireTenant ? " AND r.tenant_id = @AmbientTenantId" : string.Empty;

		// WHICH QUESTION THIS ASKS IS THE WHOLE POINT. Asking whether the REQUEST exists separates the benign
		// already-written case from a caller naming a request that is not here; asking whether the row being
		// written exists is a proxy, and the wrong one, because a pair on file under any other request would
		// answer yes and let a bad request id pass as benign.
		var (present, held) = await connection.QuerySingleAsync<(long Present, long Held)>(new CommandDefinition(
			$"SELECT COUNT(1) AS Present, "
			+ "COUNT(1) FILTER (WHERE r.claim_identity = @ClaimIdentity) AS Held "
			+ $"FROM {_options.FullRequestsTableName} r "
			+ $"WHERE r.request_id = @RequestId{tenantPredicate}",
			new { RequestId = requestId, ClaimIdentity = claimIdentity, AmbientTenantId = tenant.TenantId },
			transaction,
			cancellationToken: cancellationToken,
			commandTimeout: _options.CommandTimeoutSeconds)).ConfigureAwait(false);

		if (present == 0)
		{
			throw new KeyNotFoundException(
				$"No erasure request with id '{requestId}' exists in this tenant, so {consequence}");
		}

		return held == 0 ? ErasureJournalWriteOutcome.ClaimLost : ErasureJournalWriteOutcome.Applied;
	}

	/// <inheritdoc />
	string IErasureHoldOrdering.OrderingDomain => RequireHoldOrdering().OrderingDomain;

	// Reached only through GetService, which answers with this store only while the lock exists. A direct
	// cast on a store whose connection names no database gets a refusal rather than an unordered decision.
	private PostgresErasureHoldOrdering RequireHoldOrdering() =>
		_holdOrdering ?? throw new InvalidOperationException(
			"This erasure store presents no hold ordering, because its connection string does not name its database.");

	/// <inheritdoc />
	async Task<HoldOrderedStageOutcome> IHoldOrderedKeyDestructionStore.StageKeyDestructionUnlessHeldAsync(
		Guid requestId,
		string keyHandle,
		string keyGeneration,
		string claimIdentity,
		ErasureSealGrant? seal,
		Func<CancellationToken, Task<bool>> isHeldAsync,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrEmpty(keyHandle);
		ArgumentException.ThrowIfNullOrEmpty(keyGeneration);
		ArgumentException.ThrowIfNullOrWhiteSpace(claimIdentity);
		ArgumentNullException.ThrowIfNull(isHeldAsync);
		var ordering = RequireHoldOrdering();

		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		await using var connection = new NpgsqlConnection(_options.ConnectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
		await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

		// SHARED, and held until this transaction ends. A hold placement takes the same lock exclusively, so
		// from here until the commit below no placement can commit: every hold that committed before this
		// decision is visible to the read on the next line, and any that commits after it does so after the
		// decision is on file.
		await ordering
			.TakeSharedAsync(connection, transaction, _options.CommandTimeoutSeconds, cancellationToken)
			.ConfigureAwait(false);

		if (await isHeldAsync(cancellationToken).ConfigureAwait(false))
		{
			await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
			return HoldOrderedStageOutcome.Held;
		}

		var staged = await StageCoreAsync(
			connection, transaction, requestId, keyHandle, keyGeneration, claimIdentity, seal, cancellationToken)
			.ConfigureAwait(false);

		if (staged != ErasureJournalWriteOutcome.Applied)
		{
			await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
			return staged == ErasureJournalWriteOutcome.SealLost
				? HoldOrderedStageOutcome.SealLost
				: HoldOrderedStageOutcome.ClaimLost;
		}

		await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
		return HoldOrderedStageOutcome.Staged;
	}

	/// <inheritdoc />
	public async Task<IReadOnlyList<string>> GetStagedKeyGenerationsAsync(
		Guid requestId,
		string keyHandle,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrEmpty(keyHandle);

		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		var tenant = AmbientScope;
		var tenantPredicate = _requireTenant ? " AND r.tenant_id = @AmbientTenantId" : string.Empty;

		// EVERY REQUEST OF THE SAME SUBJECT, not this request alone. The named request selects the subject and
		// the tenant; the intents come from any request filed for that subject in that tenant. A handle an
		// earlier request scheduled for destruction reads as holding nothing when the next request reaches it,
		// so the earlier intent is the only record of what the material was.
		//
		// Still joined through the named request, so another tenant's staged intents read as absent: a staged
		// generation is a backend token for live material, and one tenant must not be able to enumerate
		// another's.
		var sql = $@"
			SELECT DISTINCT i.key_generation
			FROM {_options.FullRequestsTableName} r
			JOIN {_options.FullRequestsTableName} o
			  ON o.tenant_id = r.tenant_id AND o.data_subject_id_hash = r.data_subject_id_hash
			JOIN {_options.FullDestructionIntentsTableName} i ON i.request_id = o.request_id
			WHERE r.request_id = @RequestId AND i.key_handle = @KeyHandle{tenantPredicate}";

		await using var connection = new NpgsqlConnection(_options.ConnectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		var generations = await connection.QueryAsync<string>(new CommandDefinition(
			sql,
			new { RequestId = requestId, KeyHandle = keyHandle, AmbientTenantId = tenant.TenantId },
			cancellationToken: cancellationToken,
			commandTimeout: _options.CommandTimeoutSeconds)).ConfigureAwait(false);

		return [.. generations];
	}

	/// <inheritdoc />
	public async Task<ErasureJournalWriteOutcome> RecordKeyDestroyedAsync(
		Guid requestId,
		string keyHandle,
		string keyGeneration,
		string claimIdentity,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrEmpty(keyHandle);
		ArgumentException.ThrowIfNullOrEmpty(keyGeneration);
		ArgumentException.ThrowIfNullOrWhiteSpace(claimIdentity);

		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		var tenant = AmbientScope;
		var tenantPredicate = _requireTenant ? " AND r.tenant_id = @AmbientTenantId" : string.Empty;

		// WRITTEN FOR THE HOLDER OF THE CLAIM, OR FOR A CALLER WHOSE OWN REQUEST STAGED THIS PAIR. Both terms
		// are in the statement that writes, so neither can drift from it, and the request must exist in this
		// tenant either way, so a record can never be written into another tenant's partition.
		//
		// The second term is what keeps a destruction from being lost. An executor that staged the pair, was
		// told by the key provider that it is destroyed, and then lost its claim is the only holder of that
		// answer; refusing it here leaves a destruction that no later pass can put on the ledger when the key
		// provider cannot be asked again. The intent proves this request decided to destroy the pair. It does
		// not prove this CALLER destroyed it, which is why a caller records only what it read before its call
		// to the key provider.
		//
		// THE LEDGER KEY IS THE PAIR (handle, generation). It used to be (request, handle), which absorbed a
		// second destruction at one handle -- a different generation and a real destruction -- as a duplicate.
		var sql = $@"
			INSERT INTO {_options.FullDestroyedKeysTableName} (key_generation, request_id, key_handle, destroyed_at, recorded_by)
			SELECT @KeyGeneration, @RequestId, @KeyHandle, @Now, '{RecordedBy.FrameworkErasure}'
			FROM {_options.FullRequestsTableName} r
			WHERE r.request_id = @RequestId{tenantPredicate}
			  AND (r.claim_identity = @ClaimIdentity
			       OR EXISTS (
				       SELECT 1 FROM {_options.FullDestructionIntentsTableName} i
				       WHERE i.request_id = r.request_id AND i.key_handle = @KeyHandle
				         AND i.key_generation = @KeyGeneration))
			ON CONFLICT (key_handle, key_generation) DO NOTHING";

		await using var connection = new NpgsqlConnection(_options.ConnectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		var affected = await connection.ExecuteAsync(new CommandDefinition(
			sql,
			new
			{
				KeyGeneration = keyGeneration,
				RequestId = requestId,
				KeyHandle = keyHandle,
				ClaimIdentity = claimIdentity,
				Now = _timeProvider.GetUtcNow(),
				AmbientTenantId = tenant.TenantId,
			},
			cancellationToken: cancellationToken,
			commandTimeout: _options.CommandTimeoutSeconds)).ConfigureAwait(false);

		// ASKED EVERY TIME, not only when no row was written: the answer is about the CLAIM, and the write
		// above no longer tells us that. A caller that no longer holds the request is told to stop whether or
		// not its record was written; a request that does not exist is an anomaly and is raised.
		var outcome = await ClassifyKeyJournalWriteAsync(
			connection,
			null,
			requestId,
			claimIdentity,
			"a destroyed key cannot be recorded against it. This throws rather than returning quietly: the "
			+ "record is what lets a retry attest a destruction an earlier pass performed and what lets a read "
			+ "report the subject's erasure, so losing it silently would make that erasure permanently "
			+ "uncertifiable.",
			cancellationToken).ConfigureAwait(false);

		// AN INTENT IS REMOVED ONLY AFTER ITS LEDGER ROW IS KNOWN TO EXIST, and these are the two ways to know
		// it: this statement wrote the row, or the claim is held and the statement found the row already
		// there. A superseded caller whose statement wrote nothing knows neither, so its intent stays.
		//
		// IT NEEDS ORDERING, NOT ATOMICITY, which is why there is no transaction around the pair. A crash
		// between the insert and the delete leaves a stale intent, and a stale intent is harmless by
		// construction: the read predicate cannot name this table. The reverse order is the one that is
		// unsafe -- an intent deleted before its ledger row exists recreates the unrepairable window the
		// staging table was introduced to close.
		if (affected > 0 || outcome == ErasureJournalWriteOutcome.Applied)
		{
			await DeleteStagedIntentAsync(connection, requestId, keyHandle, keyGeneration, cancellationToken)
				.ConfigureAwait(false);
		}

		return outcome;
	}

	/// <inheritdoc />
	public async Task<ErasureJournalWriteOutcome> RecordHandleOutcomeAsync(
		Guid requestId,
		ErasureHandleOutcome outcome,
		string claimIdentity,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(claimIdentity);
		var entry = ErasureHandleOutcomeJson.Entry(outcome);

		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		var tenant = AmbientScope;
		var tenantPredicate = _requireTenant ? " AND r.tenant_id = @AmbientTenantId" : string.Empty;

		// APPENDED, in the one statement that tests the claim. Appending needs no read first, so there is no
		// window in which two writers each replace the other's entry; the latest entry for a handle is the one
		// a read reports.
		var sql = $@"
			UPDATE {_options.FullRequestsTableName} r
			SET handle_outcomes = COALESCE(r.handle_outcomes, '[]'::jsonb) || jsonb_build_array(CAST(@Entry AS jsonb)),
				updated_at = @Now
			WHERE r.request_id = @RequestId{tenantPredicate}
			  AND r.claim_identity = @ClaimIdentity";

		await using var connection = new NpgsqlConnection(_options.ConnectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		var affected = await connection.ExecuteAsync(new CommandDefinition(
			sql,
			new
			{
				RequestId = requestId,
				Entry = entry,
				ClaimIdentity = claimIdentity,
				Now = _timeProvider.GetUtcNow(),
				AmbientTenantId = tenant.TenantId,
			},
			cancellationToken: cancellationToken,
			commandTimeout: _options.CommandTimeoutSeconds)).ConfigureAwait(false);

		if (affected > 0)
		{
			return ErasureJournalWriteOutcome.Applied;
		}

		// Nothing was appended, so "the claim is held" is not a success here the way it is for an idempotent
		// insert: the only ways to change no row are a lost claim and a missing request.
		_ = await ClassifyKeyJournalWriteAsync(
			connection,
			null,
			requestId,
			claimIdentity,
			"an outcome for one of its key handles cannot be recorded against it.",
			cancellationToken).ConfigureAwait(false);

		return ErasureJournalWriteOutcome.ClaimLost;
	}

	/// <summary>
	/// Removes a staged intent whose destruction is now recorded in the ledger.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Housekeeping, and it FAILS OPEN on purpose. By the time this runs the destruction is irreversible and
	/// its ledger row is committed, so the request must be able to reach completion; letting a cleanup failure
	/// propagate would turn a successful, recorded erasure into a failed one and leave the subject
	/// uncertifiable over a row nobody reads. The cost of the failure is one orphaned row in a table the read
	/// predicate cannot see.
	/// </para>
	/// <para>
	/// Without this the intents table grows by one row per key per request, forever. It is bounded here rather
	/// than by a sweep because the exact moment the row becomes redundant is known precisely at this call
	/// site and nowhere else.
	/// </para>
	/// <para>
	/// Removed for EVERY request of the same data subject, because the staged read is subject-wide and one
	/// ledger row answers for all of them: an intent another request of the subject staged for this same
	/// generation is just as redundant once the row exists.
	/// </para>
	/// </remarks>
	private async Task DeleteStagedIntentAsync(
		NpgsqlConnection connection,
		Guid requestId,
		string keyHandle,
		string keyGeneration,
		CancellationToken cancellationToken)
	{
		try
		{
			_ = await connection.ExecuteAsync(new CommandDefinition(
				$"DELETE FROM {_options.FullDestructionIntentsTableName} i "
				+ $"USING {_options.FullRequestsTableName} r, {_options.FullRequestsTableName} o "
				+ "WHERE r.request_id = @RequestId "
				+ "AND o.tenant_id = r.tenant_id AND o.data_subject_id_hash = r.data_subject_id_hash "
				+ "AND i.request_id = o.request_id AND i.key_handle = @KeyHandle "
				+ "AND i.key_generation = @KeyGeneration",
				new { RequestId = requestId, KeyHandle = keyHandle, KeyGeneration = keyGeneration },
				cancellationToken: cancellationToken,
				commandTimeout: _options.CommandTimeoutSeconds)).ConfigureAwait(false);
		}
		catch (NpgsqlException ex)
		{
			LogStagedIntentNotCleanedUp(keyHandle, ex);
		}
	}
	/// <inheritdoc />
	public async Task RecordDestroyedGenerationAsync(
		string keyHandle,
		string keyGeneration,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrEmpty(keyHandle);
		ArgumentException.ThrowIfNullOrEmpty(keyGeneration);

		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		// NO request, and it is NULL rather than a sentinel because the caller genuinely has none -- a consumer
		// who destroyed a key through their own process has no erasure request to name. The HANDLE is supplied,
		// because it is part of the ledger's key and a caller asserting a destruction knows what it destroyed.
		// The provenance column is what records that this row rests on the caller's assertion; it is not
		// inferred from the null request.
		//
		// NOT gated on a request row existing, which is the one structural difference from the framework's own
		// write, and it is the whole point of this member: there is no request. The evidence is the caller's
		// assertion, which the contract states they own.
		//
		// ON CONFLICT DO NOTHING, so re-asserting a pair already on file is a no-op and the FIRST instant
		// stands. A later assertion must not move a recorded destruction's timestamp.
		var sql = $@"
			INSERT INTO {_options.FullDestroyedKeysTableName} (key_generation, request_id, key_handle, destroyed_at, recorded_by)
			VALUES (@KeyGeneration, NULL, @KeyHandle, @Now, '{RecordedBy.CallerAssertion}')
			ON CONFLICT (key_handle, key_generation) DO NOTHING";

		await using var connection = new NpgsqlConnection(_options.ConnectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		// Not caught, by contract: a caller that believed it recorded a destruction it did not would see the
		// subject's reads fail with no indication why.
		_ = await connection.ExecuteAsync(new CommandDefinition(
			sql,
			new { KeyHandle = keyHandle, KeyGeneration = keyGeneration, Now = _timeProvider.GetUtcNow() },
			cancellationToken: cancellationToken,
			commandTimeout: _options.CommandTimeoutSeconds)).ConfigureAwait(false);
	}

	/// <inheritdoc />
	/// <inheritdoc />
	/// <remarks>
	/// TRUE: a committed row is on disk in the compliance schema and outlives the process. The write path
	/// awaits the commit before returning, so a caller that has returned from
	/// <see cref="RecordMintIntentAsync"/> holds a row an erasure will enumerate after any crash.
	/// </remarks>
	public bool IsDurable => true;

	/// <inheritdoc />
	public async Task<long> RecordMintIntentAsync(
		string keyHandle,
		TenantId tenantId,
		string dataSubjectIdHash,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(keyHandle);
		ArgumentNullException.ThrowIfNull(tenantId);
		ArgumentException.ThrowIfNullOrWhiteSpace(dataSubjectIdHash);

		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		await using var connection = new NpgsqlConnection(_options.ConnectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		// ONE STATEMENT: the seal test, the epoch read and the intent write. It used to be an insert followed
		// by a read of the row; an epoch read apart from the write could be one a seal had already raised, and
		// a key the erasure then destroyed would validate.
		//
		// A SEALED SUBJECT WRITES NOTHING: the insert's source row exists only while no seal is recorded, so
		// no row is inserted and an abandoned row is not re-armed. Sealed means a seal is recorded, lapsed or
		// not.
		//
		// The insert is attempted only when the handle has no row or an abandoned one, so the ordinary case
		// -- a handle already on file -- writes and locks nothing. ON CONFLICT still decides a race between
		// two first writers: a lost race is a SUCCESS by contract, and the conflict arm re-arms only an
		// abandoned intent of the SAME owner and subject. minted_at is never written here.
		//
		// NOT CAUGHT, by contract. Returning normally tells the caller the row is durable, and the caller
		// then creates a key; swallowing a failure creates a key nothing will ever enumerate.
		var sql = $@"
			WITH seal AS (
				SELECT epoch, sealed_by, sealed_by_request
				FROM {_options.FullSubjectSealsTableName}
				WHERE tenant_id = @TenantId AND data_subject_id_hash = @SubjectHash
			), prior AS (
				SELECT tenant_id, data_subject_id_hash, minted_at, abandoned_at
				FROM {_options.FullMintedKeysTableName}
				WHERE key_handle = @KeyHandle
			), written AS (
				INSERT INTO {_options.FullMintedKeysTableName} AS m
					(key_handle, tenant_id, data_subject_id_hash, intent_at, minted_at, abandoned_at)
				SELECT @KeyHandle, @TenantId, @SubjectHash, @Now, NULL, NULL
				WHERE NOT EXISTS (SELECT 1 FROM seal WHERE sealed_by IS NOT NULL)
				  AND NOT EXISTS (SELECT 1 FROM prior WHERE minted_at IS NOT NULL OR abandoned_at IS NULL)
				ON CONFLICT (key_handle) DO UPDATE
					SET abandoned_at = NULL
					WHERE m.minted_at IS NULL AND m.abandoned_at IS NOT NULL
					  AND m.tenant_id = EXCLUDED.tenant_id
					  AND m.data_subject_id_hash = EXCLUDED.data_subject_id_hash
				RETURNING 1
			)
			SELECT
				COALESCE((SELECT epoch FROM seal), 0) AS Epoch,
				COALESCE((SELECT sealed_by IS NOT NULL FROM seal), FALSE) AS Sealed,
				(SELECT sealed_by_request FROM seal) AS SealedByRequest,
				(SELECT tenant_id FROM prior) AS PriorTenantId,
				(SELECT data_subject_id_hash FROM prior) AS PriorSubjectHash,
				(SELECT count(*) FROM written) AS Written";

		// Twice at most. The second pass exists for one case: a first writer that lost the insert race to
		// another, whose row was not yet visible to this statement's read, so its owner could not be compared.
		for (var attempt = 0; ; attempt++)
		{
			var read = await connection.QuerySingleAsync<MintIntentRead>(new CommandDefinition(
				sql,
				new
				{
					KeyHandle = keyHandle,
					TenantId = tenantId.Value,
					SubjectHash = dataSubjectIdHash,
					Now = _timeProvider.GetUtcNow(),
				},
				cancellationToken: cancellationToken,
				commandTimeout: _options.CommandTimeoutSeconds)).ConfigureAwait(false);

			// A HANDLE ALREADY ON FILE UNDER A DIFFERENT OWNER OR SUBJECT IS REFUSED, not absorbed. The row is
			// what an erasure enumerates by, so letting a second owner's write silently keep the first owner's
			// row would make the handle enumerate for the wrong subject. The handle is a digest over (owner,
			// subject), so disagreement here means a derivation collision or a caller passing terms the handle
			// was not derived from, and both are defects to report rather than record.
			if (read.PriorTenantId is not null
				&& (!string.Equals(read.PriorTenantId, tenantId.Value, StringComparison.Ordinal)
					|| !string.Equals(read.PriorSubjectHash, dataSubjectIdHash, StringComparison.Ordinal)))
			{
				throw new InvalidOperationException(
					$"Key handle '{keyHandle}' is already recorded in the mint ledger for a different data "
					+ "subject or owner. A handle names the thing an erasure destroys, so recording it twice "
					+ "under different terms would make it enumerate for the wrong subject. The key was NOT "
					+ "minted.");
			}

			if (read.Sealed)
			{
				throw SubjectSealedForErasureException.Sealed(read.SealedByRequest);
			}

			if (read.PriorTenantId is not null || read.Written > 0 || attempt > 0)
			{
				return read.Epoch;
			}
		}
	}

	/// <summary>What the write path's first statement read and did.</summary>
	[SuppressMessage("Performance", "CA1812:Avoid uninstantiated internal classes", Justification = "Dapper materializes this type.")]
	private sealed class MintIntentRead
	{
		public long Epoch { get; init; }

		public bool Sealed { get; init; }

		public Guid? SealedByRequest { get; init; }

		public string? PriorTenantId { get; init; }

		public string? PriorSubjectHash { get; init; }

		public long Written { get; init; }
	}

	/// <summary>The terms every sealed statement addresses the seal row by.</summary>
	private const string SealHeldPredicate = @"
				WHERE s.tenant_id = @SealOwner AND s.data_subject_id_hash = @SealSubject
				  AND s.sealed_by = @ClaimIdentity AND s.epoch = @SealEpoch";

	private async Task<bool> IsSealHeldAsync(
		NpgsqlConnection connection,
		NpgsqlTransaction? transaction,
		ErasureSealGrant seal,
		CancellationToken cancellationToken) =>
		await connection.ExecuteScalarAsync<long>(new CommandDefinition(
			$"SELECT count(*) FROM {_options.FullSubjectSealsTableName} s{SealHeldPredicate}",
			new
			{
				SealOwner = seal.Owner.Value,
				SealSubject = seal.DataSubjectIdHash,
				seal.ClaimIdentity,
				SealEpoch = seal.Epoch,
			},
			transaction,
			cancellationToken: cancellationToken,
			commandTimeout: _options.CommandTimeoutSeconds)).ConfigureAwait(false) > 0;

	/// <inheritdoc />
	public async Task<ErasureSealResult> SealAsync(
		Guid requestId,
		TenantId owner,
		string dataSubjectIdHash,
		string claimIdentity,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(owner);
		ArgumentException.ThrowIfNullOrWhiteSpace(dataSubjectIdHash);
		ArgumentException.ThrowIfNullOrWhiteSpace(claimIdentity);

		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		var tenant = AmbientScope;
		var tenantPredicate = _requireTenant ? " AND tenant_id = @AmbientTenantId" : string.Empty;

		// ONE STATEMENT. The epoch rises and the holder is recorded together, and only for the holder of the
		// request's claim. THE LAPSE IS JUDGED BY now() AT THE SERVER, inside this statement: a lapse decided
		// against a caller's clock would be a comparison between two machines. The seal's lease is the
		// claim's, so the execution that re-claims a stopped request finds the seal lapsed at the same instant.
		var sql = $@"
			WITH claim AS (
				SELECT claim_expires_at
				FROM {_options.FullRequestsTableName}
				WHERE request_id = @RequestId{tenantPredicate} AND claim_identity = @ClaimIdentity
			), prior AS (
				SELECT sealed_by_request
				FROM {_options.FullSubjectSealsTableName}
				WHERE tenant_id = @Owner AND data_subject_id_hash = @Subject
			), sealed AS (
				INSERT INTO {_options.FullSubjectSealsTableName} AS s
					(tenant_id, data_subject_id_hash, epoch, sealed_by, sealed_by_request, seal_expires_at)
				SELECT @Owner, @Subject, 1, @ClaimIdentity, @RequestId, COALESCE(c.claim_expires_at, now())
				FROM claim c
				ON CONFLICT (tenant_id, data_subject_id_hash) DO UPDATE
					SET epoch = s.epoch + 1,
						sealed_by = EXCLUDED.sealed_by,
						sealed_by_request = EXCLUDED.sealed_by_request,
						seal_expires_at = EXCLUDED.seal_expires_at
					WHERE s.sealed_by IS NULL OR s.seal_expires_at <= now() OR s.sealed_by = EXCLUDED.sealed_by
				RETURNING s.epoch
			)
			SELECT
				(SELECT epoch FROM sealed) AS Epoch,
				(SELECT count(*) FROM claim) AS ClaimHeld,
				(SELECT sealed_by_request FROM prior) AS HeldByRequest";

		await using var connection = new NpgsqlConnection(_options.ConnectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		var verdict = await connection.QuerySingleAsync<SealVerdict>(new CommandDefinition(
			sql,
			new
			{
				RequestId = requestId,
				Owner = owner.Value,
				Subject = dataSubjectIdHash,
				ClaimIdentity = claimIdentity,
				AmbientTenantId = tenant.TenantId,
			},
			cancellationToken: cancellationToken,
			commandTimeout: _options.CommandTimeoutSeconds)).ConfigureAwait(false);

		if (verdict.Epoch is { } epoch)
		{
			return new ErasureSealResult(
				ErasureSealOutcome.Granted, new ErasureSealGrant(owner, dataSubjectIdHash, claimIdentity, epoch), null);
		}

		return verdict.ClaimHeld == 0
			? new ErasureSealResult(ErasureSealOutcome.ClaimLost, null, null)
			: new ErasureSealResult(ErasureSealOutcome.HeldByAnother, null, verdict.HeldByRequest);
	}

	/// <summary>What a seal attempt reports, read from one snapshot.</summary>
	[SuppressMessage("Performance", "CA1812:Avoid uninstantiated internal classes", Justification = "Dapper materializes this type.")]
	private sealed class SealVerdict
	{
		public long? Epoch { get; init; }

		public long ClaimHeld { get; init; }

		public Guid? HeldByRequest { get; init; }
	}

	/// <inheritdoc />
	public async Task<MintLedgerSnapshot?> ListHandlesAsync(ErasureSealGrant seal, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(seal);

		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		await using var connection = new NpgsqlConnection(_options.ConnectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		// ONE STATEMENT: the seal is presented, the intents that never completed are abandoned, and the rows
		// are listed. Without the seal term an erasure another erasure superseded could take a fresh
		// enumeration and destroy a key written after its successor certified.
		//
		// THE ABANDON AND A WRITER'S CONFIRMATION ARE TWO UPDATES OF ONE ROW, so the row lock orders them:
		// whichever commits first is seen by the other. A row this statement abandons belongs to a writer
		// that read an earlier epoch, and that writer is refused when it validates.
		//
		// COMPLETE OR THROW, as for the unsealed enumeration: no limit and no paging.
		var rows = (await connection.QueryAsync<(long Held, string? KeyHandle, DateTimeOffset? MintedAt)>(
			new CommandDefinition(
				$@"WITH held AS (
						SELECT 1 FROM {_options.FullSubjectSealsTableName} s{SealHeldPredicate}
					), adopted AS (
						UPDATE {_options.FullMintedKeysTableName} m
						SET abandoned_at = @Now
						WHERE m.tenant_id = @SealOwner AND m.data_subject_id_hash = @SealSubject
						  AND m.minted_at IS NULL AND m.abandoned_at IS NULL
						  AND EXISTS (SELECT 1 FROM held)
						RETURNING 1
					)
					SELECT (SELECT count(*) FROM held) AS Held, m.key_handle AS KeyHandle, m.minted_at AS MintedAt
					FROM (SELECT (SELECT count(*) FROM adopted) AS adopted_count) one
					LEFT JOIN {_options.FullMintedKeysTableName} m
						ON m.tenant_id = @SealOwner AND m.data_subject_id_hash = @SealSubject",
				new
				{
					SealOwner = seal.Owner.Value,
					SealSubject = seal.DataSubjectIdHash,
					seal.ClaimIdentity,
					SealEpoch = seal.Epoch,
					Now = _timeProvider.GetUtcNow(),
				},
				cancellationToken: cancellationToken,
				commandTimeout: _options.CommandTimeoutSeconds)).ConfigureAwait(false)).ToList();

		if (rows.Count == 0 || rows[0].Held == 0)
		{
			return null;
		}

		// Every row not confirmed is abandoned by now: it already was, or this statement abandoned it.
		IReadOnlyList<string> minted = [.. rows.Where(r => r.KeyHandle is not null && r.MintedAt is not null).Select(r => r.KeyHandle!)];
		IReadOnlyList<string> abandoned = [.. rows.Where(r => r.KeyHandle is not null && r.MintedAt is null).Select(r => r.KeyHandle!)];

		return new MintLedgerSnapshot(minted, [], abandoned);
	}

	/// <inheritdoc />
	public async Task<bool> IsHeldAsync(ErasureSealGrant seal, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(seal);

		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		await using var connection = new NpgsqlConnection(_options.ConnectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		return await IsSealHeldAsync(connection, null, seal, cancellationToken).ConfigureAwait(false);
	}

	/// <inheritdoc />
	public async Task<bool> ReleaseAsync(ErasureSealGrant seal, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(seal);

		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		await using var connection = new NpgsqlConnection(_options.ConnectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		// THE HOLDER'S SEAL AND NO OTHER, and the epoch stays where the seal put it.
		return await connection.ExecuteAsync(new CommandDefinition(
			$@"UPDATE {_options.FullSubjectSealsTableName} s
				SET sealed_by = NULL, sealed_by_request = NULL, seal_expires_at = NULL{SealHeldPredicate}",
			new
			{
				SealOwner = seal.Owner.Value,
				SealSubject = seal.DataSubjectIdHash,
				seal.ClaimIdentity,
				SealEpoch = seal.Epoch,
			},
			cancellationToken: cancellationToken,
			commandTimeout: _options.CommandTimeoutSeconds)).ConfigureAwait(false) > 0;
	}

	/// <inheritdoc />
	public async Task<ErasureWriteOutcome> RecordCompletionAsync(
		ErasureSealGrant seal,
		Guid requestId,
		int keysDeleted,
		int recordsAffected,
		Guid certificateId,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(seal);

		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		var tenant = AmbientScope;
		var tenantPredicate = _requireTenant ? " AND tenant_id = @AmbientTenantId" : string.Empty;

		// THE COMPLETION REQUIRES THE SEAL AT THE CALLER'S EPOCH, and releases that seal and no other. The
		// release runs first and takes the seal row's lock, so its predicate is judged against the row as it
		// is when this statement owns it; the completion is then written only if the release was. A completion
		// is therefore never recorded by an erasure another erasure has superseded.
		//
		// NO UNRESOLVED INTENT may exist for the subject: a key may still come into existence behind one.
		var sql = $@"
			WITH pending AS (
				SELECT count(*) AS n
				FROM {_options.FullMintedKeysTableName}
				WHERE tenant_id = @SealOwner AND data_subject_id_hash = @SealSubject
				  AND minted_at IS NULL AND abandoned_at IS NULL
			), released AS (
				UPDATE {_options.FullSubjectSealsTableName} s
				SET sealed_by = NULL, sealed_by_request = NULL, seal_expires_at = NULL{SealHeldPredicate}
				  AND (SELECT n FROM pending) = 0
				  AND EXISTS (
					SELECT 1 FROM {_options.FullRequestsTableName}
					WHERE request_id = @RequestId{tenantPredicate}
					  AND status IN ({InRunStatusList}) AND claim_identity = @ClaimIdentity)
				RETURNING 1
			), done AS (
				UPDATE {_options.FullRequestsTableName}
				SET status = @Status,
					keys_deleted = @KeysDeleted,
					records_affected = @RecordsAffected,
					certificate_id = @CertificateId,
					completed_at = @Now,
					updated_at = @Now
				WHERE request_id = @RequestId{tenantPredicate}
				  AND status IN ({InRunStatusList})
				  AND claim_identity = @ClaimIdentity
				  AND EXISTS (SELECT 1 FROM released)
				RETURNING 1
			)
			SELECT
				(SELECT count(*) FROM done) AS Completed,
				(SELECT n FROM pending) AS Pending,
				(SELECT count(*) FROM {_options.FullSubjectSealsTableName} s{SealHeldPredicate}) AS SealHeld,
				(SELECT count(*) FROM {_options.FullRequestsTableName}
				 WHERE request_id = @RequestId{tenantPredicate}) AS RequestExists,
				(SELECT count(*) FROM {_options.FullRequestsTableName}
				 WHERE request_id = @RequestId{tenantPredicate} AND claim_identity = @ClaimIdentity) AS ClaimHeld,
				(SELECT count(*) FROM {_options.FullRequestsTableName}
				 WHERE request_id = @RequestId{tenantPredicate}
				   AND status IN ({InRunStatusList})) AS InRun";

		await using var connection = new NpgsqlConnection(_options.ConnectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		// One transaction, so a release whose completion then found the request gone from the run is undone:
		// the seal is released with the completion or not at all.
		await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

		var verdict = await connection.QuerySingleAsync<SealedCompletionVerdict>(new CommandDefinition(
			sql,
			new
			{
				RequestId = requestId,
				Status = (int)ErasureRequestStatus.Completed,
				KeysDeleted = keysDeleted,
				RecordsAffected = recordsAffected,
				CertificateId = certificateId,
				Now = _timeProvider.GetUtcNow(),
				seal.ClaimIdentity,
				SealOwner = seal.Owner.Value,
				SealSubject = seal.DataSubjectIdHash,
				SealEpoch = seal.Epoch,
				AmbientTenantId = tenant.TenantId,
			},
			transaction,
			cancellationToken: cancellationToken,
			commandTimeout: _options.CommandTimeoutSeconds)).ConfigureAwait(false);

		if (verdict.Completed > 0)
		{
			await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
			return ErasureWriteOutcome.Applied;
		}

		await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);

		if (verdict.SealHeld == 0)
		{
			return ErasureWriteOutcome.SealLost;
		}

		if (verdict.RequestExists > 0 && verdict.ClaimHeld == 0)
		{
			return verdict.InRun > 0
				? ErasureWriteOutcome.ClaimLost
				: ErasureWriteOutcome.NoLongerInRun;
		}

		if (verdict.Pending > 0)
		{
			return ErasureWriteOutcome.MintInFlight;
		}

		throw new KeyNotFoundException(
			$"No erasure request with id '{requestId}' exists in the ambient tenant, so no completion can "
			+ "be recorded against it. The two conditions are deliberately indistinguishable: telling a "
			+ "caller which one applied would let it probe another tenant's requests by id.");
	}

	/// <summary>What a sealed completion reports, read from one snapshot.</summary>
	[SuppressMessage("Performance", "CA1812:Avoid uninstantiated internal classes", Justification = "Dapper materializes this type.")]
	private sealed class SealedCompletionVerdict
	{
		public long Completed { get; init; }

		public long Pending { get; init; }

		public long SealHeld { get; init; }

		public long RequestExists { get; init; }

		public long ClaimHeld { get; init; }

		/// <summary>
		/// One when the request's status still admits a completion. A hold does not touch the seal, so
		/// without this term a held request is reported as one a successor took over.
		/// </summary>
		public long InRun { get; init; }
	}

	/// <inheritdoc />
	public async Task<MintLedgerSnapshot> ListHandlesAsync(
		TenantId tenantId,
		string dataSubjectIdHash,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(tenantId);
		ArgumentException.ThrowIfNullOrWhiteSpace(dataSubjectIdHash);

		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		await using var connection = new NpgsqlConnection(_options.ConnectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		// BOTH TERMS ARE PREDICATES, and neither is an ambient value. The owner is the one the erasure's
		// own request recorded; the storage partition plays no part here. These two columns carry the C
		// collation precisely so this comparison is bytewise, matching the service's ordinal comparison --
		// a case-folding collation would let one owner's rows answer for another's.
		//
		// NO LIMIT and NO PAGING: the contract is COMPLETE ENUMERATION OR THROW. A truncated list is
		// indistinguishable from a subject with fewer handles, so the erasure would destroy the page it
		// received and certify. The set is bounded by the number of obligation classes a subject's data
		// spans, which is small.
		//
		// NOT CAUGHT, by contract. An enumeration that cannot be completed must not degrade to a short
		// list; the exception leaves the request non-terminal and retryable instead of falsely attested.
		// ONE STATEMENT, SPLIT IN MEMORY. Two queries -- one for minted, one for pending -- could observe a
		// row moving between them and return it in neither set, which is the window this snapshot exists to
		// close.
		var rows = await connection.QueryAsync<(string KeyHandle, DateTimeOffset? MintedAt, DateTimeOffset? AbandonedAt)>(
			new CommandDefinition(
				$@"SELECT key_handle, minted_at, abandoned_at
					FROM {_options.FullMintedKeysTableName}
					WHERE tenant_id = @TenantId AND data_subject_id_hash = @SubjectHash",
				new { TenantId = tenantId.Value, SubjectHash = dataSubjectIdHash },
				cancellationToken: cancellationToken,
				commandTimeout: _options.CommandTimeoutSeconds)).ConfigureAwait(false);

		var materialised = rows.ToList();

		IReadOnlyList<string> minted = [.. materialised.Where(r => r.MintedAt is not null).Select(r => r.KeyHandle)];
		IReadOnlyList<string> pending =
			[.. materialised.Where(r => r.MintedAt is null && r.AbandonedAt is null).Select(r => r.KeyHandle)];
		IReadOnlyList<string> abandoned =
			[.. materialised.Where(r => r.MintedAt is null && r.AbandonedAt is not null).Select(r => r.KeyHandle)];

		return new MintLedgerSnapshot(minted, pending, abandoned);
	}

	/// <inheritdoc />
	public async Task<bool> MarkMintedAsync(string keyHandle, long sealEpoch, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(keyHandle);

		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		await using var connection = new NpgsqlConnection(_options.ConnectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		// ONE STATEMENT: the epoch test, the seal test and the row write. The answer depends on the epoch and
		// the seal alone; a subject with no seal row is unsealed at epoch zero. "Unsealed" without the epoch
		// would miss a seal that came and went since the intent, and with it the destruction of the key the
		// caller is about to use.
		//
		// The row is written only when it changes: a pending or abandoned row is confirmed when valid, and a
		// pending row is abandoned when not. A row already confirmed is never touched, so the first
		// confirmation instant stands and the ordinary case writes nothing.
		var valid = await connection.QuerySingleOrDefaultAsync<bool?>(new CommandDefinition(
			$@"WITH v AS (
					SELECT m.key_handle,
						(COALESCE(s.epoch, 0) = @SealEpoch AND s.sealed_by IS NULL) AS ok
					FROM {_options.FullMintedKeysTableName} m
					LEFT JOIN {_options.FullSubjectSealsTableName} s
						ON s.tenant_id = m.tenant_id AND s.data_subject_id_hash = m.data_subject_id_hash
					WHERE m.key_handle = @KeyHandle
				), u AS (
					UPDATE {_options.FullMintedKeysTableName} m
					SET minted_at = CASE WHEN v.ok THEN @Now ELSE NULL END,
						abandoned_at = CASE WHEN v.ok THEN NULL ELSE @Now END
					FROM v
					WHERE m.key_handle = v.key_handle
					  AND m.minted_at IS NULL
					  AND (v.ok OR m.abandoned_at IS NULL)
					RETURNING 1
				)
				SELECT ok FROM v",
			new { KeyHandle = keyHandle, SealEpoch = sealEpoch, Now = _timeProvider.GetUtcNow() },
			cancellationToken: cancellationToken,
			commandTimeout: _options.CommandTimeoutSeconds)).ConfigureAwait(false);

		// NO ROW AT ALL: the caller skipped the intent step, and a key may now exist at a handle no erasure
		// enumerates. Never read as a refusal, and never as success.
		return valid ?? throw new InvalidOperationException(
			$"No mint-ledger row exists for key handle '{keyHandle}', so its key creation cannot be "
			+ "confirmed. The row is written before the key is created, always; its absence means the "
			+ "intent step was skipped and a key may exist at a handle no erasure can enumerate.");
	}

	/// <inheritdoc />
	public async ValueTask<bool> IsGenerationDestroyedAsync(
		string keyHandle,
		string keyGeneration,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrEmpty(keyHandle);
		ArgumentException.ThrowIfNullOrEmpty(keyGeneration);

		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		// NO tenant predicate, deliberately, and NOT an oversight. The statement is addressed by the ledger's
		// whole PRIMARY KEY, so it already selects at most one row; a tenant term on such a statement cannot
		// admit a foreign row and its only reachable effect is turning the correct row into none. Here that
		// effect is the catastrophic one in reverse: a read of a genuinely erased subject would stop reporting
		// their erasure and start failing, permanently. The HANDLE is a KEY COMPONENT and not a tenant term:
		// it is what makes "one tenant cannot name another's row" true by construction. This comment used to
		// rest that claim on a generation being minted by the backend and not derivable from a subject, which
		// is true of every shipped provider and is NOT something a consumer-supplied one is obliged to satisfy.
		//
		// The intents table is NOT named here, and must never be: a staged generation describes material that
		// may still be live.
		var sql = $"SELECT COUNT(1) FROM {_options.FullDestroyedKeysTableName} "
			+ "WHERE key_handle = @KeyHandle AND key_generation = @KeyGeneration";

		await using var connection = new NpgsqlConnection(_options.ConnectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		var found = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
			sql,
			new { KeyHandle = keyHandle, KeyGeneration = keyGeneration },
			cancellationToken: cancellationToken,
			commandTimeout: _options.CommandTimeoutSeconds)).ConfigureAwait(false);

		return found > 0;
	}

	/// <inheritdoc />
	public async Task<ErasureWriteOutcome> UpdateStatusAsync(
		Guid requestId,
		ErasureRequestStatus status,
		ErasureRequestStatus? expectedStatus,
		string? errorMessage,
		string? claimIdentity,
		CancellationToken cancellationToken)
	{
		// Custody has its own door. Refused rather than quietly handled: a second door would advance a
		// request into the claimed status for a caller holding no identity, and every fenced write it
		// then made would compare against nothing.
		if (status == ErasureRequestStatus.InProgress)
		{
			throw new ArgumentException(
				"The in-progress status records CUSTODY and may only be written by ClaimForExecutionAsync, "
				+ "which is the only member that mints the identity a fenced write presents.",
				nameof(status));
		}

		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		var tenant = AmbientScope;
		var tenantPredicate = _requireTenant ? " AND tenant_id = @AmbientTenantId" : string.Empty;

		// ONE statement, and the diagnostic columns come from the SAME snapshot as the UPDATE. A bare
		// affected-row count cannot tell "no such request" from "another claim holds it" from "that
		// transition is illegal", and those three oblige different things of the caller: report it, stand
		// down silently, report a defect. A second round trip to find out would be a second linearization
		// point, which is exactly what the claim was bought to avoid.
		//
		// THE CLAIM TERM, and the expiry appears in ONE arm of it only. A presented identity is compared
		// for equality and nothing else, because A LAPSE DOES NOT REVOKE -- a holder whose run outlasted
		// its own lease but whom nobody superseded still owns the row and its writes still apply. The
		// expiry is consulted only when NO identity is presented, which is a supervisor asserting that
		// nobody is working on the request.
		var sql = $@"
			WITH target AS (
				SELECT status, claim_identity, claim_expires_at
				FROM {_options.FullRequestsTableName}
				WHERE request_id = @RequestId{tenantPredicate}
			), written AS (
				UPDATE {_options.FullRequestsTableName}
				SET status = @Status,
					error_message = @ErrorMessage,
					updated_at = @Now,
					-- CompletedExceptConcurrentWrites FINISHES the request, so it records a completion
					-- instant: that path destroyed the keys and persisted a signed certificate, and its
					-- own message tells the consumer to erase the subject again once the writes stop --
					-- a NEW request. A status can be relabelled; an instant cannot, which is what lets
					-- the guard below see it. RecordCompletionAsync never sees this outcome.
					completed_at = CASE
						WHEN @Status = {(int)ErasureRequestStatus.CompletedExceptConcurrentWrites} AND completed_at IS NULL
							THEN @Now
						ELSE completed_at
					END,
					claim_identity = NULL,
					claim_expires_at = NULL
				WHERE request_id = @RequestId{tenantPredicate}
				  AND (@ExpectedStatus IS NULL OR status = @ExpectedStatus)
				  -- A LEGAL HOLD IS OUTSIDE THE FENCE, and for the same reason the destruction ledger is:
				  -- refusing it loses something the law requires rather than preventing a false claim. A
				  -- hold recorded while an executor holds the claim MUST land, or the hold is silently
				  -- dropped and the run completes over data the controller asserted a basis to retain.
				  -- The asymmetry is this subsystem's own: withholding an erasure is recoverable by
				  -- releasing the hold; destroying held records is not.
				  AND (@Status = {(int)ErasureRequestStatus.BlockedByLegalHold}
				       OR (CASE
				         WHEN @ClaimIdentity IS NULL
				           THEN (claim_identity IS NULL OR claim_expires_at <= now())
				         ELSE claim_identity = @ClaimIdentity
				       END))
				  AND (@Status <> {(int)ErasureRequestStatus.Scheduled}
				       OR status NOT IN (
				           {(int)ErasureRequestStatus.InProgress},
				           {(int)ErasureRequestStatus.AwaitingKeyDestruction},
				           {(int)ErasureRequestStatus.Completed},
				           {(int)ErasureRequestStatus.Cancelled}))
				  AND (@Status <> {(int)ErasureRequestStatus.AwaitingKeyDestruction}
				       OR status IN (
				           {(int)ErasureRequestStatus.InProgress},
				           {(int)ErasureRequestStatus.AwaitingKeyDestruction}))
				  -- THE HOLD IS OUTSIDE THE CLAIM FENCE AND INSIDE TERMINALITY. The exemption above is
				  -- about the FENCE only. Without this term the hold also bypassed the terminal set, and
				  -- two individually legal steps composed into a forbidden one: BlockedByLegalHold is a
				  -- PERMITTED SOURCE for Scheduled, because that is how a hold is released, so a hold
				  -- written over a Completed request laundered a status that may never be re-offered into
				  -- one that may. The release path then re-offered it, the erasure ran twice, and a SECOND
				  -- completion certificate was signed for one erasure -- evidence a consumer hands an
				  -- auditor. Neither step is wrong alone, which is why no single-step reading of this
				  -- predicate finds it.
				  --
				  -- Terminal only, and NOT the owned statuses: a hold MUST still land on a claimed,
				  -- mid-run request, which is the case it matters most for. A hold over a finished erasure
				  -- can withhold nothing -- the keys are destroyed -- so refusing it costs no capability.
				  AND (@Status <> {(int)ErasureRequestStatus.BlockedByLegalHold}
				       OR status NOT IN (
				           {(int)ErasureRequestStatus.Completed},
				           {(int)ErasureRequestStatus.Cancelled}))
				  -- A FINISHED REQUEST IS NEVER RE-OFFERED, WHATEVER STATUS IT CURRENTLY CARRIES. This
				  -- is the guard the status partition above cannot be, because it rests on HISTORY and no
				  -- predicate over a (prior, target) pair can see history.
				  --
				  -- The partition refuses Completed and Cancelled as sources for Scheduled, correctly. But
				  -- EVERY unconditional target that is not itself terminal is a one-step exit from that
				  -- set, and Failed, PartiallyCompleted and CompletedExceptConcurrentWrites all are. So
				  -- Completed -> Failed -> Scheduled is two ordinary supervisor writes with no legal hold
				  -- and no exemption, and both steps are individually legal. The second step CANNOT be
				  -- forbidden: resetting a genuinely failed request is how a transient failure is ever
				  -- retried, and the conformance kit positively requires it.
				  --
				  -- So the invariant rests on a DURABLE, MONOTONE FACT about the request's own history:
				  -- it has finished if it carries a completion instant or a cancellation instant. Both are
				  -- written only by the paths that END a request and neither is ever cleared, so no
				  -- relabelling erases them. Same statement, so one indivisible act with the write.
				  --
				  -- NOT keyed on certificate existence, which was the previous attempt and was WRONG in
				  -- the direction that leaves personal data in place: a PARTIAL erasure holds a
				  -- certificate too, so an evidence-keyed guard stranded it and the locations the pass
				  -- could not reach were never erased. Two certificates for one request are legitimate.
				  --
				  -- Cancellation is the OPPOSITE harm and the worse one: a cancelled request has no
				  -- certificate at all, so an evidence-keyed guard could not see it, and re-offering one
				  -- destroys the keys of a subject whose erasure the controller called off.
				  AND (@Status <> {(int)ErasureRequestStatus.Scheduled}
				       OR (completed_at IS NULL AND cancelled_at IS NULL))
				  -- A RETENTION-CONVERGENCE DEFERRAL IS A PRE-OUTCOME STATE and may not be written over a
				  -- request that has reached an outcome. Keyed on the SOURCE STATUS, not on the durable-outcome
				  -- instants above, because those cannot express it: a request at BlockedByLegalHold or at
				  -- AwaitingKeyDestruction carries neither instant, and a deferral written over either would
				  -- replace a legal hold or a pending key destruction with a statement about one instance's
				  -- deployment view. Mirrors the transition authority's allowlist, which the conformance kit
				  -- compares against this predicate cell by cell.
				AND (@Status <> {(int)ErasureRequestStatus.AwaitingRetentionConvergence}
				     OR status IN (
				         {(int)ErasureRequestStatus.Pending},
				         {(int)ErasureRequestStatus.Scheduled},
				         {(int)ErasureRequestStatus.InProgress},
				         {(int)ErasureRequestStatus.AwaitingRetentionConvergence}))
				RETURNING 1
			), unsealed AS (
				-- THE SEAL THIS REQUEST HOLDS IS CLEARED BY THE STATEMENT THAT TAKES IT OUT OF ITS RUN. Every
				-- status write ends custody, so a seal left naming this request would refuse key provisioning
				-- for its data subject with no executor left to release it.
				UPDATE {_options.FullSubjectSealsTableName}
				SET sealed_by = NULL, sealed_by_request = NULL, seal_expires_at = NULL
				WHERE sealed_by_request = @RequestId AND EXISTS (SELECT 1 FROM written)
				RETURNING 1
			)
			SELECT
				(SELECT count(*) FROM written) AS WrittenCount,
				(SELECT count(*) FROM target) AS TargetCount,
				(SELECT count(*) FROM target
				 WHERE CASE
				         WHEN @ClaimIdentity IS NULL
				           THEN (claim_identity IS NULL OR claim_expires_at <= now())
				         ELSE claim_identity = @ClaimIdentity
				       END) AS ClaimOk";

		await using var connection = new NpgsqlConnection(_options.ConnectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		var verdict = await connection.QuerySingleAsync<StatusWriteVerdict>(new CommandDefinition(sql,
			new
			{
				RequestId = requestId,
				Status = (int)status,
				ExpectedStatus = expectedStatus is null ? (int?)null : (int)expectedStatus,
				ErrorMessage = errorMessage,
				// The audit stamp, and ONLY the audit stamp. The lapse comparison above uses now() at the
				// server: a process-side instant there would make a lapse a comparison between two
				// machines' clocks, which is the one comparison that may never decide anything.
				Now = _timeProvider.GetUtcNow(),
				// Passed as a plain string so the driver infers text rather than the column's width. A
				// parameter typed to varchar(64) would silently truncate a 65-character presented
				// identity into a match against a 64-character stored one.
				ClaimIdentity = claimIdentity,
				AmbientTenantId = tenant.TenantId
			},
			cancellationToken: cancellationToken, commandTimeout: _options.CommandTimeoutSeconds)).ConfigureAwait(false);

		return verdict.ToOutcome();
	}

	/// <inheritdoc />
	public async Task<ErasureClaimResult> ClaimForExecutionAsync(
		Guid requestId,
		ErasureRequestStatus expectedStatus,
		TimeSpan claimDuration,
		CancellationToken cancellationToken)
	{
		// Zero is legal and yields an already-lapsed claim, which is the only lever a provider-agnostic
		// conformance test has to construct one without controlling a clock. Negative is not: it would be
		// a claim that expired before it was granted, which no caller can mean.
		ArgumentOutOfRangeException.ThrowIfLessThan(claimDuration, TimeSpan.Zero);

		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		var tenant = AmbientScope;
		var tenantPredicate = _requireTenant ? " AND tenant_id = @AmbientTenantId" : string.Empty;

		// ONE conditional UPDATE, so the status test, the status write, the identity and the expiry all
		// become visible together or not at all. Two statements would let a second caller observe the
		// status it needs between them, be granted as well, and then write past a fence comparing
		// against its own identity -- a weakened postcondition no sequential test can observe.
		//
		// The expiry is now() + the duration AT THE SERVER, and every lapse test compares against now()
		// at the server too. Nothing here takes an instant from the caller.
		//
		// Claiming from Scheduled ADVANCES the status; claiming from AwaitingKeyDestruction leaves it
		// alone, because that status is a STAGE of the work rather than a statement about who is doing
		// it. One unconditional SET would silently un-stage a request mid-confirmation.
		var sql = $@"
			WITH target AS (
				SELECT status, claim_identity, claim_expires_at, scheduled_execution_at
				FROM {_options.FullRequestsTableName}
				WHERE request_id = @RequestId{tenantPredicate}
			), granted AS (
				UPDATE {_options.FullRequestsTableName}
				SET claim_identity = @ClaimIdentity,
					claim_expires_at = now() + @ClaimDuration,
					status = CASE WHEN @ExpectedStatus = {(int)ErasureRequestStatus.Scheduled} THEN {(int)ErasureRequestStatus.InProgress} ELSE status END,
					executed_at = CASE WHEN @ExpectedStatus = {(int)ErasureRequestStatus.Scheduled} THEN @Now ELSE executed_at END,
					updated_at = @Now
				WHERE request_id = @RequestId{tenantPredicate}
				  AND status = @ExpectedStatus
				  AND (claim_identity IS NULL OR claim_expires_at <= now())
				  AND (@ExpectedStatus <> {(int)ErasureRequestStatus.Scheduled} OR scheduled_execution_at <= @DueAt)
				RETURNING 1
			)
			SELECT
				(SELECT count(*) FROM granted) AS GrantedCount,
				(SELECT count(*) FROM target) AS TargetCount,
				(SELECT count(*) FROM target WHERE status = @ExpectedStatus) AS StatusOk,
				(SELECT count(*) FROM target
				 WHERE claim_identity IS NOT NULL AND claim_expires_at > now()) AS LiveClaim,
				(SELECT count(*) FROM target
				 WHERE status = @ExpectedStatus
				   AND @ExpectedStatus = {(int)ErasureRequestStatus.Scheduled}
				   AND (scheduled_execution_at IS NULL OR scheduled_execution_at > @DueAt)) AS NotDue";

		// Minted here and nowhere else, and opaque by construction: a GUID carries no order anyone could
		// compare, which is what the contract requires of it.
		var identity = Guid.NewGuid().ToString("N");

		await using var connection = new NpgsqlConnection(_options.ConnectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		var verdict = await connection.QuerySingleAsync<ClaimVerdict>(new CommandDefinition(sql,
			new
			{
				RequestId = requestId,
				ExpectedStatus = (int)expectedStatus,
				ClaimIdentity = identity,
				ClaimDuration = claimDuration,
				Now = _timeProvider.GetUtcNow(),
				// THE GRACE PERIOD IS ENFORCED AT THE CLAIM. The scheduled instant was computed from the same
				// clock by the service that filed the request, and the scheduler's due query reads it too, so
				// the claim and the schedule cannot disagree about whether a request is due.
				DueAt = _timeProvider.GetUtcNow(),
				AmbientTenantId = tenant.TenantId
			},
			cancellationToken: cancellationToken, commandTimeout: _options.CommandTimeoutSeconds)).ConfigureAwait(false);

		if (verdict.GrantedCount > 0)
		{
			return ErasureClaimResult.Granted(identity);
		}

		if (verdict.TargetCount == 0)
		{
			return ErasureClaimResult.NotFound();
		}

		// CUSTODY IS TESTED BEFORE STATUS, and the order is load-bearing rather than stylistic. Granting a
		// claim from Scheduled ADVANCES the status, so a second contender arriving a moment later finds the
		// row in the claimed status -- and answering StatusMismatch there obliges the caller to STOP
		// OFFERING the request. That is wrong in the direction this mechanism exists to prevent: the
		// request IS coming back when the holder's claim lapses, and a caller told otherwise strands it.
		if (verdict.LiveClaim > 0)
		{
			return ErasureClaimResult.AlreadyClaimed();
		}

		if (verdict.NotDue > 0)
		{
			return ErasureClaimResult.NotDue();
		}

		return ErasureClaimResult.StatusMismatch();
	}

	/// <summary>Whether the request exists at all, and whether this caller still holds its claim.</summary>
	/// <remarks>
	/// Two counts rather than one, because a single query filtering on both columns cannot tell an
	/// absent request from a superseded claim, and the caller must do opposite things about them.
	/// </remarks>
	private sealed class CompletionPresence
	{
		/// <summary>One when the request exists in this tenant, zero when it does not.</summary>
		public long RequestExists { get; init; }

		/// <summary>One when the request still carries the identity this caller presented.</summary>
		public long ClaimHeld { get; init; }

		/// <summary>
		/// One when the request's status is still one a completion may be recorded over, zero when a hold
		/// or a cancellation has taken it out of the run.
		/// </summary>
		public long InRun { get; init; }
	}

	/// <summary>
	/// The statuses a completion may be recorded over, as a SQL <c>IN</c> list.
	/// </summary>
	/// <remarks>
	/// One copy, because the completion UPDATE and the diagnostic query that explains its refusal must ask
	/// the same question. Two literals would be free to drift, and a drift here is silent: the UPDATE
	/// would refuse a status the diagnostic still counted as in-run, so the refusal would be reported as a
	/// lost claim and the caller would wait for a successor that does not exist.
	/// </remarks>
	private static readonly string InRunStatusList =
		$"{(int)ErasureRequestStatus.Scheduled}, {(int)ErasureRequestStatus.InProgress}, "
		+ $"{(int)ErasureRequestStatus.AwaitingKeyDestruction}";

	/// <summary>The three counts a status write reports, read from one snapshot.</summary>
	private sealed class StatusWriteVerdict
	{
		public long WrittenCount { get; init; }

		public long TargetCount { get; init; }

		public long ClaimOk { get; init; }

		/// <summary>Maps the counts onto the outcome, testing success first and by name.</summary>
		public ErasureWriteOutcome ToOutcome() =>
			WrittenCount > 0 ? ErasureWriteOutcome.Applied
			: TargetCount == 0 ? ErasureWriteOutcome.NotFound
			: ClaimOk == 0 ? ErasureWriteOutcome.ClaimLost
			: ErasureWriteOutcome.StatusRefused;
	}

	/// <summary>The three counts a claim attempt reports, read from one snapshot.</summary>
	private sealed class ClaimVerdict
	{
		public long GrantedCount { get; init; }

		public long TargetCount { get; init; }

		public long StatusOk { get; init; }

		public long LiveClaim { get; init; }

		public long NotDue { get; init; }
	}

	/// <inheritdoc />
	public async Task<ErasureWriteOutcome> RecordCompletionAsync(
		Guid requestId,
		int keysDeleted,
		int recordsAffected,
		Guid certificateId,
		string claimIdentity,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(claimIdentity);

		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		var tenant = AmbientScope;
		var tenantPredicate = _requireTenant ? " AND tenant_id = @AmbientTenantId" : string.Empty;

		var sql = $@"
			UPDATE {_options.FullRequestsTableName}
			SET status = @Status,
				keys_deleted = @KeysDeleted,
				records_affected = @RecordsAffected,
				certificate_id = @CertificateId,
				completed_at = @Now,
				updated_at = @Now
			WHERE request_id = @RequestId{tenantPredicate}
			  AND status IN ({InRunStatusList})
			  AND claim_identity = @ClaimIdentity";

		// THE FENCE, and it compares the identity and ONLY the identity. No expiry term: a lapse does not
		// revoke, so a holder nobody superseded still completes its own run. Were the expiry tested here,
		// an executor that had already destroyed a subject's keys and overrun its lease would be refused
		// the certificate attesting what it had done -- the erasure performed, and nothing able to say so.

		await using var connection = new NpgsqlConnection(_options.ConnectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		// The affected count is the whole check, which is why it is no longer discarded. An UPDATE that
		// matches nothing is a perfectly successful statement, so throwing the result away turned
		// "there is no such request" into "recorded". This surface produces the evidence a consumer hands
		// to an auditor: a completion recorded against a request that does not exist attests to erasing
		// something nobody asked to erase, and nothing anywhere reports it.
		var affected = await connection.ExecuteAsync(new CommandDefinition(sql,
			new
			{
				RequestId = requestId,
				Status = (int)ErasureRequestStatus.Completed,
				KeysDeleted = keysDeleted,
				RecordsAffected = recordsAffected,
				CertificateId = certificateId,
				Now = _timeProvider.GetUtcNow(),
				// Plain string so the driver infers text rather than the column's width: a parameter typed
				// to varchar(64) would truncate a presented 65-character identity into a false match.
				ClaimIdentity = claimIdentity,
				AmbientTenantId = tenant.TenantId
			}, cancellationToken: cancellationToken, commandTimeout: _options.CommandTimeoutSeconds)).ConfigureAwait(false);

		if (affected > 0)
		{
			return ErasureWriteOutcome.Applied;
		}

		// ABSENCE, SUPERSESSION AND LEAVING THE RUN ALL YIELD ZERO FROM A SINGLE QUERY THAT FILTERS ON ALL
		// THREE COLUMNS, and they oblige DIFFERENT things of the caller, so they are asked separately. A
		// superseded claim is an ordinary race the caller stands down from silently, expecting the
		// successor to finish. An ABSENT request is the anomaly this member has always thrown for, and a
		// completion for a request that does not exist is a defect in the caller. A request that LEFT THE
		// RUN -- a legal hold or a cancellation recorded mid-run, which releases custody as it writes --
		// is also stood down from, but no successor exists, so reporting it as a lost claim tells an
		// operator the request is in hand when it is parked until a human acts.
		//
		// THE IN-RUN TERM IS WHY THIS QUERY SELECTS THE STATUS COLUMN AT ALL. Without it the second and
		// third cases are structurally indistinguishable here, and an outcome naming the third would have
		// no information to be produced from.
		var presence = await connection.QuerySingleAsync<CompletionPresence>(new CommandDefinition(
			$@"SELECT
				(SELECT count(*) FROM {_options.FullRequestsTableName}
				 WHERE request_id = @RequestId{tenantPredicate}) AS RequestExists,
				(SELECT count(*) FROM {_options.FullRequestsTableName}
				 WHERE request_id = @RequestId{tenantPredicate}
				   AND claim_identity = @ClaimIdentity) AS ClaimHeld,
				(SELECT count(*) FROM {_options.FullRequestsTableName}
				 WHERE request_id = @RequestId{tenantPredicate}
				   AND status IN ({InRunStatusList})) AS InRun",
			new { RequestId = requestId, ClaimIdentity = claimIdentity, AmbientTenantId = tenant.TenantId },
			cancellationToken: cancellationToken, commandTimeout: _options.CommandTimeoutSeconds)).ConfigureAwait(false);

		if (presence.RequestExists > 0 && presence.ClaimHeld == 0)
		{
			return presence.InRun > 0
				? ErasureWriteOutcome.ClaimLost
				: ErasureWriteOutcome.NoLongerInRun;
		}

		throw new KeyNotFoundException(
			$"No erasure request with id '{requestId}' exists in the ambient tenant, so no completion can "
			+ "be recorded against it. The two conditions are deliberately indistinguishable: telling a "
			+ "caller which one applied would let it probe another tenant's requests by id.");
	}

	/// <inheritdoc />
	public async Task<bool> RecordCancellationAsync(
		Guid requestId,
		string reason,
		string cancelledBy,
		CancellationToken cancellationToken)
	{
		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		var tenant = AmbientScope;
		var tenantPredicate = _requireTenant ? " AND tenant_id = @AmbientTenantId" : string.Empty;

		var sql = $@"
			UPDATE {_options.FullRequestsTableName}
			SET status = @Status,
				cancellation_reason = @Reason,
				cancelled_by = @CancelledBy,
				cancelled_at = @Now,
				updated_at = @Now
			WHERE request_id = @RequestId
			  AND status IN ({(int)ErasureRequestStatus.Pending}, {(int)ErasureRequestStatus.Scheduled}){tenantPredicate}";

		await using var connection = new NpgsqlConnection(_options.ConnectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		var affected = await connection.ExecuteAsync(new CommandDefinition(sql,
			new
			{
				RequestId = requestId,
				Status = (int)ErasureRequestStatus.Cancelled,
				Reason = reason,
				CancelledBy = cancelledBy,
				Now = _timeProvider.GetUtcNow(),
				AmbientTenantId = tenant.TenantId
			}, cancellationToken: cancellationToken, commandTimeout: _options.CommandTimeoutSeconds)).ConfigureAwait(false);

		return affected > 0;
	}

	/// <inheritdoc />
	/// <remarks>
	/// ESTATE-WIDE BY DESIGN — deliberately not tenant-scoped, and the asymmetry is load-bearing. The
	/// erasure scheduler drains every tenant's due requests in one background pass with no ambient tenant
	/// established, exactly as the outbox drain does; scoping it would resolve the tenant as absent, return
	/// the empty set, and stall erasure permanently while still satisfying a safety-only test. Each row
	/// carries its own tenant, so the scheduler establishes a per-request scope as it drains. This surface
	/// is reachable only through <see cref="IErasureQueryStore"/>, which a per-tenant caller does not take
	/// a dependency on.
	/// </remarks>
	public async Task<IReadOnlyList<ErasureStatus>> GetScheduledRequestsAsync(
		int maxResults,
		CancellationToken cancellationToken)
	{
		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		var sql = $@"
			SELECT request_id, data_subject_id_hash, id_type, tenant_id, tenant_partition, scope, legal_basis_v2,
				   external_reference, requested_by, requested_at, scheduled_execution_at,
				   executed_at, completed_at, cancelled_at, cancellation_reason, cancelled_by,
				   status, keys_deleted, records_affected, certificate_id, error_message, updated_at
			FROM {_options.FullRequestsTableName}
			WHERE (status = {(int)ErasureRequestStatus.Scheduled} AND scheduled_execution_at <= @Now)
			   OR (status = {(int)ErasureRequestStatus.InProgress} AND claim_expires_at <= now())
			ORDER BY scheduled_execution_at
			LIMIT @MaxResults";

		// THE SECOND DISJUNCT IS WHAT MAKES AN INTERRUPTED ERASURE COME BACK. A request whose executor
		// died stays in the claimed status with nothing to advance it, and this query is the only thing
		// that offers work -- so without the lapse term it is excluded forever, correctly and silently,
		// and the subject's data is never erased. Compared against now() AT THE SERVER, never against the
		// @Now the first disjunct binds: a lapse decided against a caller's clock is a comparison between
		// two machines, which is the one comparison that may never decide anything.

		await using var connection = new NpgsqlConnection(_options.ConnectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		var rows = await connection.QueryAsync<ErasureRequestRow>(
			new CommandDefinition(sql, new { MaxResults = maxResults, Now = _timeProvider.GetUtcNow() },
				cancellationToken: cancellationToken, commandTimeout: _options.CommandTimeoutSeconds)).ConfigureAwait(false);

		return rows.Select(r => r.ToStatus()).ToList();
	}

	/// <inheritdoc />
	public async Task<IReadOnlyList<ErasureStatus>> GetAwaitingKeyDestructionRequestsAsync(
		int pageNumber, int pageSize, CancellationToken cancellationToken)
	{
		// NOT DiscoverByStatusAsync, and the divergence is deliberate: this status is the only one a
		// confirmation pass CLAIMS from, so a live claim means another confirmer already holds the
		// request. Offering it anyway makes the second confirmer take a claim it cannot get, be refused
		// at its first write, and log a defect on every poll for as long as the first one holds -- a
		// defect report that says nothing is wrong. The hold-deferred query keeps the shared helper
		// because nothing claims a deferred request.
		// THE PAGING GUARDS ARE THE SHARED HELPER'S, COPIED RATHER THAN PARAPHRASED. My first
		// hand-written version dropped the widened offset, so paging at int.MaxValue overflowed to a
		// wrapped negative, which LINQ and both engines read as "skip nothing" -- a page far past the
		// end returned the FIRST page instead of nothing. A tenant-scope arm caught it.
		ArgumentOutOfRangeException.ThrowIfLessThan(pageNumber, 1);
		ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
		ArgumentOutOfRangeException.ThrowIfGreaterThan(pageSize, 1000);

		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		// ESTATE-WIDE AND DELIBERATELY UNSCOPED, like the other background discovery surfaces: this runs
		// from a host that has no tenant, so a tenant predicate here returns nothing and the whole
		// confirmation pass silently stops. The claim exclusion below is the only new term.
		var sql = $@"
			SELECT request_id, data_subject_id_hash, id_type, tenant_id, tenant_partition, scope, legal_basis_v2,
				   external_reference, requested_by, requested_at, scheduled_execution_at,
				   executed_at, completed_at, cancelled_at, cancellation_reason, cancelled_by,
				   status, keys_deleted, records_affected, certificate_id, error_message, updated_at
			FROM {_options.FullRequestsTableName}
			WHERE status = {(int)ErasureRequestStatus.AwaitingKeyDestruction}
			  AND (claim_identity IS NULL OR claim_expires_at <= now())
			ORDER BY requested_at, request_id
			LIMIT @PageSize OFFSET @Offset";

		await using var connection = new NpgsqlConnection(_options.ConnectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		var rows = await connection.QueryAsync<ErasureRequestRow>(
			new CommandDefinition(sql,
				new { PageSize = pageSize, Offset = ((long)pageNumber - 1) * pageSize },
				cancellationToken: cancellationToken, commandTimeout: _options.CommandTimeoutSeconds)).ConfigureAwait(false);

		return rows.Select(r => r.ToStatus()).ToList();
	}

	/// <inheritdoc />
	public Task<IReadOnlyList<ErasureStatus>> GetHoldDeferredRequestsAsync(
		int pageNumber, int pageSize, CancellationToken cancellationToken) =>
		DiscoverByStatusAsync(ErasureRequestStatus.BlockedByLegalHold, pageNumber, pageSize, cancellationToken);

	/// <summary>
	/// The estate-wide discovery statement both background members are served by.
	/// </summary>
	/// <remarks>
	/// Shared deliberately: the two members differ only in the status they look for, and what drifts
	/// between hand-copied discovery statements is the paging, the ordering and the tenancy rather than
	/// the constant. In particular this statement carries NO ambient-tenant term, which the nearest
	/// sibling statements in this file DO -- a background worker runs under no tenant scope, so an
	/// ambient term here would return an empty set under multi-tenancy and the work would silently
	/// never be done. The unique tie-breaker is what makes the page boundary stable when requested
	/// times tie.
	/// </remarks>
	private async Task<IReadOnlyList<ErasureStatus>> DiscoverByStatusAsync(
		ErasureRequestStatus status, int pageNumber, int pageSize, CancellationToken cancellationToken)
	{
		ArgumentOutOfRangeException.ThrowIfLessThan(pageNumber, 1);
		ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
		ArgumentOutOfRangeException.ThrowIfGreaterThan(pageSize, 1000);
		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
		var sql = $@"
			SELECT request_id, data_subject_id_hash, id_type, tenant_id, tenant_partition, scope, legal_basis_v2,
				   external_reference, requested_by, requested_at, scheduled_execution_at,
				   executed_at, completed_at, cancelled_at, cancellation_reason, cancelled_by,
				   status, keys_deleted, records_affected, certificate_id, error_message, updated_at
			FROM {_options.FullRequestsTableName}
			WHERE status = @Status
			ORDER BY requested_at, request_id
			LIMIT @PageSize OFFSET @Offset";
		await using var connection = new NpgsqlConnection(_options.ConnectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
		var rows = await connection.QueryAsync<ErasureRequestRow>(new CommandDefinition(sql,
			new { Status = (int)status, PageSize = pageSize, Offset = ((long)pageNumber - 1) * pageSize },
			cancellationToken: cancellationToken, commandTimeout: _options.CommandTimeoutSeconds)).ConfigureAwait(false);
		return rows.Select(row => row.ToStatus()).ToList();
	}

	/// <inheritdoc />
	public async Task<IReadOnlyList<ErasureStatus>> ListRequestsAsync(
		ErasureRequestStatus? status,
		string? tenantId,
		DateTimeOffset? fromDate,
		DateTimeOffset? toDate,
		int pageNumber,
		int pageSize,
		CancellationToken cancellationToken)
	{
		ArgumentOutOfRangeException.ThrowIfLessThan(pageNumber, 1);
		ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
		ArgumentOutOfRangeException.ThrowIfGreaterThan(pageSize, 1000);

		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		var whereClauses = new List<string>();
		var parameters = new DynamicParameters();

		// The ambient term is added FIRST and unconditionally under multi-tenancy, so it is a floor rather
		// than an alternative. The caller's own tenantId is then ANDed onto it below: two equality terms can
		// only intersect, so asking for another tenant yields the empty set instead of that tenant's rows,
		// and omitting the argument no longer removes the predicate. Widening is not expressible here — it
		// would take changing this AND to an OR.
		var tenant = AmbientScope;
		if (_requireTenant)
		{
			whereClauses.Add("tenant_id = @AmbientTenantId");
			parameters.Add("AmbientTenantId", tenant.TenantId);
		}

		if (status.HasValue)
		{
			whereClauses.Add("status = @Status");
			parameters.Add("Status", (int)status.Value);
		}

		if (!string.IsNullOrEmpty(tenantId))
		{
			whereClauses.Add("tenant_id = @TenantId");
			parameters.Add("TenantId", tenantId);
		}

		if (fromDate.HasValue)
		{
			whereClauses.Add("requested_at >= @FromDate");
			parameters.Add("FromDate", fromDate.Value);
		}

		if (toDate.HasValue)
		{
			whereClauses.Add("requested_at <= @ToDate");
			parameters.Add("ToDate", toDate.Value);
		}

		var whereClause = whereClauses.Count > 0
			? "WHERE " + string.Join(" AND ", whereClauses)
			: string.Empty;

		var offset = (pageNumber - 1) * pageSize;
		parameters.Add("Offset", offset);
		parameters.Add("PageSize", pageSize);

		var sql = $@"
			SELECT request_id, data_subject_id_hash, id_type, tenant_id, tenant_partition, scope, legal_basis_v2,
				   external_reference, requested_by, requested_at, scheduled_execution_at,
				   executed_at, completed_at, cancelled_at, cancellation_reason, cancelled_by,
				   status, keys_deleted, records_affected, certificate_id, error_message, updated_at
			FROM {_options.FullRequestsTableName}
			{whereClause}
			ORDER BY requested_at DESC
			LIMIT @PageSize OFFSET @Offset";

		await using var connection = new NpgsqlConnection(_options.ConnectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		var rows = await connection.QueryAsync<ErasureRequestRow>(
			new CommandDefinition(sql, parameters, cancellationToken: cancellationToken, commandTimeout: _options.CommandTimeoutSeconds)).ConfigureAwait(false);

		return rows.Select(r => r.ToStatus()).ToList();
	}

	/// <inheritdoc />
	public async Task SaveCertificateAsync(
		ErasureCertificate certificate,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(certificate);
		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		var sql = $@"
			INSERT INTO {_options.FullCertificatesTableName}
				(certificate_id, request_id, data_subject_reference, request_received_at, completed_at,
				 method, summary, verification, legal_basis_v2, signature, retain_until,
				 exceptions, generated_at, version, created_at, payload)
			VALUES
				(@CertificateId, @RequestId, @DataSubjectReference, @RequestReceivedAt, @CompletedAt,
				 @Method, @Summary::jsonb, @Verification::jsonb, @LegalBasisV2, @Signature, @RetainUntil,
				 @Exceptions::jsonb, @GeneratedAt, @Version, @CreatedAt, @Payload)";

		await using var connection = new NpgsqlConnection(_options.ConnectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		try
		{
			_ = await connection.ExecuteAsync(new CommandDefinition(sql, new
		{
			certificate.Payload.CertificateId,
			certificate.Payload.RequestId,
			certificate.Payload.DataSubjectReference,
			certificate.Payload.RequestReceivedAt,
			certificate.Payload.CompletedAt,
			Method = (int)certificate.Payload.Method,
			Summary = JsonSerializer.Serialize(
				certificate.Payload.Summary,
				PostgresComplianceJsonContext.Default.ErasureSummary),
			Verification = JsonSerializer.Serialize(
				certificate.Payload.Verification,
				PostgresComplianceJsonContext.Default.VerificationSummary),
			LegalBasisV2 = (int)certificate.Payload.LegalBasis,
			certificate.Signature,
			certificate.Payload.RetainUntil,
			Exceptions = JsonSerializer.Serialize(
				certificate.Payload.Exceptions,
				PostgresComplianceJsonContext.Default.IReadOnlyListErasureException),
			certificate.Payload.GeneratedAt,
			certificate.Payload.Version,
			CreatedAt = _timeProvider.GetUtcNow(),

			// The document itself. Every column above is an INDEX -- something a query filters or joins on --
			// and nothing above is read back into the payload. A column has a type, and TIMESTAMPTZ cannot
			// hold a .NET DateTimeOffset: it keeps microseconds where the value carries hundreds of
			// nanoseconds, so a certificate reassembled from these columns came back with its instants
			// quietly rounded and no longer matched its own signature.
			Payload = ErasureCertificateCanonicalizer.ToCanonicalJson(certificate.Payload)
		}, cancellationToken: cancellationToken, commandTimeout: _options.CommandTimeoutSeconds)).ConfigureAwait(false);
		}
		catch (PostgresException ex) when (IsUniqueViolation(ex))
		{
			// A certificate is the attestation itself, so silently replacing one would rewrite evidence
			// that has already been issued. Same narrow filter, and same specific type, as the request
			// insert.
			throw DuplicateErasureCertificateException.ForCertificateId(certificate.Payload.CertificateId, ex);
		}

		LogSavedCertificate(certificate.Payload.CertificateId, certificate.Payload.RequestId);
	}

	/// <inheritdoc />
	public async Task<ErasureCertificate?> GetCertificateAsync(
		Guid requestId,
		CancellationToken cancellationToken)
	{
		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		// The certificate table carries no tenant column of its own: a certificate belongs to the request it
		// certifies, so its tenant is that request's. Scoping through the request is what keeps the join and
		// the row in agreement — adding a second tenant column would let the two disagree.
		var tenant = AmbientScope;
		var tenantPredicate = _requireTenant
			? $@" AND EXISTS (SELECT 1 FROM {_options.FullRequestsTableName} r
				  WHERE r.request_id = {_options.FullCertificatesTableName}.request_id AND r.tenant_id = @AmbientTenantId)"
			: string.Empty;

		// ORDER BY plus QueryFirstOrDefault, and the pairing IS the fix rather than a tidy-up. This read was
		// QuerySingleOrDefaultAsync against a table whose request key is a NON-UNIQUE index, so the moment a
		// request held two certificates Dapper threw InvalidOperationException here on EVERY subsequent call,
		// permanently: two signed documents stored and NEITHER retrievable by the lookup a consumer uses.
		//
		// Two certificates for one request is REACHABLE and not pathological. The partial branch issues one
		// and the completion branch issues another, each with a freshly minted id, so a request that is
		// partially completed and later completes legitimately holds two. A UNIQUE constraint would have been
		// the wrong fix: it forbids the second DOCUMENT rather than the ambiguity, and both documents are real
		// evidence an auditor may be entitled to.
		//
		// So the lookup answers with the CURRENT certificate and states that in the ordering. Newest first,
		// because a completion certificate is generated after the partial one it supersedes. The id tiebreak
		// makes the order TOTAL: without it, two certificates generated within the same tick leave the choice
		// to the engine, which is a different wrong answer per provider and per query plan.
		var sql = $@"
			SELECT certificate_id, request_id, data_subject_reference, request_received_at, completed_at,
				   method, summary, verification, legal_basis_v2, signature, retain_until,
				   exceptions, generated_at, version, payload
			FROM {_options.FullCertificatesTableName}
			WHERE request_id = @RequestId{tenantPredicate}
			ORDER BY generated_at DESC, certificate_id DESC";

		await using var connection = new NpgsqlConnection(_options.ConnectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		var row = await connection.QueryFirstOrDefaultAsync<CertificateRow>(
				new CommandDefinition(sql, new { RequestId = requestId, AmbientTenantId = tenant.TenantId }, cancellationToken: cancellationToken, commandTimeout: _options.CommandTimeoutSeconds))
			.ConfigureAwait(false);

		return row?.ToCertificate();
	}

	/// <inheritdoc />
	public async Task<ErasureCertificate?> GetCertificateByIdAsync(
		Guid certificateId,
		CancellationToken cancellationToken)
	{
		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		// Scoped through the certified request, for the same reason as the by-request lookup above.
		var tenant = AmbientScope;
		var tenantPredicate = _requireTenant
			? $@" AND EXISTS (SELECT 1 FROM {_options.FullRequestsTableName} r
				  WHERE r.request_id = {_options.FullCertificatesTableName}.request_id AND r.tenant_id = @AmbientTenantId)"
			: string.Empty;

		var sql = $@"
			SELECT certificate_id, request_id, data_subject_reference, request_received_at, completed_at,
				   method, summary, verification, legal_basis_v2, signature, retain_until,
				   exceptions, generated_at, version, payload
			FROM {_options.FullCertificatesTableName}
			WHERE certificate_id = @CertificateId{tenantPredicate}";

		await using var connection = new NpgsqlConnection(_options.ConnectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		var row = await connection.QuerySingleOrDefaultAsync<CertificateRow>(
				new CommandDefinition(sql, new { CertificateId = certificateId, AmbientTenantId = tenant.TenantId }, cancellationToken: cancellationToken, commandTimeout: _options.CommandTimeoutSeconds))
			.ConfigureAwait(false);

		return row?.ToCertificate();
	}

	/// <inheritdoc />
	/// <remarks>
	/// ESTATE-WIDE BY DESIGN, like <c>GetScheduledRequestsAsync</c>: a retention sweep that runs from a
	/// background service with no ambient tenant and must delete every tenant's expired certificates in one
	/// pass. Scoping it would silently stop honouring the retention limit for every tenant but one. It is
	/// reachable only through <see cref="IErasureCertificateStore"/>, not the per-tenant request path.
	/// </remarks>
	public async Task<int> CleanupExpiredCertificatesAsync(
		CancellationToken cancellationToken)
	{
		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		var sql = $@"
			DELETE FROM {_options.FullCertificatesTableName}
			WHERE retain_until < @Now";

		await using var connection = new NpgsqlConnection(_options.ConnectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		var deleted = await connection.ExecuteAsync(
				new CommandDefinition(sql, new { Now = _timeProvider.GetUtcNow() }, cancellationToken: cancellationToken, commandTimeout: _options.CommandTimeoutSeconds))
			.ConfigureAwait(false);

		if (deleted > 0)
		{
			LogCleanedUpCertificates(deleted);
		}

		return deleted;
	}

	/// <inheritdoc />
	public object? GetService(Type serviceType)
	{
		ArgumentNullException.ThrowIfNull(serviceType);

		if (serviceType == typeof(IErasureCertificateStore))
		{
			return this;
		}

		if (serviceType == typeof(IErasureQueryStore) || serviceType == typeof(IErasureBackgroundQueryStore))
		{
			return this;
		}

		// Offered only while the lock exists, which is only for a connection that names its database. Whether
		// the ordering EXISTS is then decided by the caller comparing this store's domain with the legal-hold
		// store's.
		if (serviceType == typeof(IHoldOrderedKeyDestructionStore) || serviceType == typeof(IErasureHoldOrdering))
		{
			return _holdOrdering is null ? null : this;
		}

		// Presented unconditionally: this store is also the mint ledger, so the seal, the epoch and the mint
		// rows are in one database and each step is one statement.
		if (serviceType == typeof(IErasureSubjectSealStore))
		{
			return this;
		}

		return null;
	}

	private string HashDataSubjectId(string dataSubjectId) =>
		_dataSubjectHasher.HashDataSubjectId(dataSubjectId);

	// CreateDefaultVerificationSummary lived here: the read path called it when the verification column
	// could not be deserialized, fabricating "Verified = false, VerifiedAt = MinValue" for a certificate
	// whose verification record was in fact unreadable. Reading the payload whole removes both the caller
	// and the need: an unreadable document is now refused rather than replaced with a plausible one.

	[LoggerMessage(LogLevel.Debug, "Saved erasure request {RequestId} scheduled for {ScheduledTime}")]
	private partial void LogSavedRequest(Guid requestId, DateTimeOffset scheduledTime);

	[LoggerMessage(LogLevel.Debug, "Saved erasure certificate {CertificateId} for request {RequestId}")]
	private partial void LogSavedCertificate(Guid certificateId, Guid requestId);

	[LoggerMessage(LogLevel.Information, "Cleaned up {Count} expired erasure certificates")]
	private partial void LogCleanedUpCertificates(int count);

	// Warning, not error: the destruction is recorded and the erasure can complete. What is left behind is
	// one row in a table the read predicate cannot name. Logged so unbounded growth has a visible cause
	// rather than being discovered as a disk-space incident nobody can attribute.
	[LoggerMessage(LogLevel.Warning,
		"A destruction for key handle {KeyHandle} was recorded in the ledger, but its staged intent could not "
		+ "be removed. The erasure is unaffected; the intent row remains and is invisible to the read path")]
	private partial void LogStagedIntentNotCleanedUp(string keyHandle, Exception exception);

	[LoggerMessage(LogLevel.Debug, "Ensured Postgres erasure schema and tables exist")]
	private partial void LogSchemaEnsured();

	/// <inheritdoc />
	/// <remarks>
	/// Provisioning is settled here, once, at host startup — not on the path of every write. A store that
	/// verified its schema inside <c>SaveRequestAsync</c> reports a deployment fault as a failure of that
	/// one erasure request, at the moment a data subject's request is being filed. Running it here means a
	/// mis-provisioned deployment fails to start instead, and by the time any write executes the check is
	/// already satisfied. The first-use call that remains on each operation is the fail-closed floor for
	/// consumers that never run the hosted service.
	/// </remarks>
	public async ValueTask ValidateSchemaAsync(CancellationToken cancellationToken)
		=> await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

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

	/// <summary>
	/// The one row this database's token fingerprint lives under. A constant, so the table holds at most
	/// one row by primary key rather than by convention.
	/// </summary>
	private const string TokenFingerprintRowId = "data-subject-token-function";

	/// <inheritdoc />
	public async Task<string> ClaimTokenFingerprintAsync(string fingerprint, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(fingerprint);

		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		return await ClaimTokenFingerprintCoreAsync(fingerprint, cancellationToken).ConfigureAwait(false);
	}

	/// <summary>
	/// Records the fingerprint if none is recorded and returns what is recorded afterwards, without
	/// entering the initialisation funnel.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Separate from the public member because initialisation itself calls this while HOLDING the
	/// initialisation lock. A core that re-entered the funnel would deadlock the first operation of every
	/// process, which is a failure mode no test of the public member alone would surface.
	/// </para>
	/// <para>
	/// <b>TWO STATEMENTS, NOT ONE, AND THE REASON IS THE TRIGGER.</b> The obvious single-statement form is
	/// <c>INSERT … ON CONFLICT DO UPDATE SET fingerprint = fingerprint RETURNING fingerprint</c>, whose
	/// self-assignment exists only to make <c>RETURNING</c> fire on the conflict arm. The shipped script
	/// installs a BEFORE UPDATE trigger that refuses any rewrite of this value, so that form would raise on
	/// the second process to start. The trigger is the more valuable of the two: it enforces write-once
	/// against an administrator at a prompt, not merely against this class, and write-once is what makes
	/// the insert-then-read pair sound. A saved round trip on a once-per-process path buys nothing worth
	/// trading for it.
	/// </para>
	/// <para>
	/// <b>A lost insert race is a SUCCESS.</b> Several processes may start together; exactly one insert
	/// wins and the others are no-ops whose read observes the winner's value. Because the value can never
	/// change afterwards, a read taken at any later instant returns the same answer, so no ordering between
	/// the racers matters and no lock is needed here.
	/// </para>
	/// <para>
	/// <b>No tenant term, deliberately, and not an oversight.</b> The token function is a property of the
	/// process, not of a tenant. The table has no tenant column at all, so the term is inexpressible rather
	/// than merely omitted — and a per-tenant fingerprint would be worse than none, recording a rotated key
	/// as correct for a tenant onboarded after the rotation while every earlier tenant was already orphaned.
	/// </para>
	/// </remarks>
	private async Task<string> ClaimTokenFingerprintCoreAsync(
		string fingerprint,
		CancellationToken cancellationToken)
	{
		// Public claims also reach this core outside initialization. Safety metadata is durable
		// independently of business work and must never enlist in the caller's transaction.
		using var claimScope = new TransactionScope(
			TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled);

		var insertSql = $@"
			INSERT INTO {_options.FullTokenFingerprintTableName} (""id"", ""fingerprint"")
			VALUES (@Id, @Fingerprint)
			ON CONFLICT (""id"") DO NOTHING";

		var selectSql = $@"
			SELECT ""fingerprint""
			FROM {_options.FullTokenFingerprintTableName}
			WHERE ""id"" = @Id";

		await using var connection = new NpgsqlConnection(_options.ConnectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		_ = await connection.ExecuteAsync(
				new CommandDefinition(
					insertSql,
					new { Id = TokenFingerprintRowId, Fingerprint = fingerprint },
					cancellationToken: cancellationToken,
					commandTimeout: _options.CommandTimeoutSeconds))
			.ConfigureAwait(false);

		var recorded = await connection.ExecuteScalarAsync<string?>(
				new CommandDefinition(
					selectSql,
					new { Id = TokenFingerprintRowId },
					cancellationToken: cancellationToken,
					commandTimeout: _options.CommandTimeoutSeconds))
			.ConfigureAwait(false);

		// Unreachable unless the row was removed between the two statements, which the trigger refuses.
		// Reported rather than coalesced to the caller's own argument: returning the argument would make
		// every mismatch compare equal and the whole check vacuous.
		return recorded
			?? throw new InvalidOperationException(
				$"The data-subject token fingerprint could not be read back from {_options.FullTokenFingerprintTableName} " +
				"immediately after it was claimed. The record is write-once and must never be deleted; a " +
				"deployment whose fingerprint row can disappear cannot detect a changed hashing key.");
	}

	/// <summary>
	/// Refuses to finish initialising when this database's records were produced by a different
	/// data-subject token function than this process computes.
	/// </summary>
	/// <remarks>
	/// Runs as the last step of initialisation, inside the initialisation lock and after the schema is
	/// known to exist, so every one of this store's operations happens-after it — the operations all await
	/// the funnel, and there is no route to a token-bound statement that bypasses it.
	/// </remarks>
	private async Task VerifyTokenFingerprintAsync(CancellationToken cancellationToken)
	{
		var mine = DataSubjectPepperFingerprint.Derive(_dataSubjectHasher);
		var recorded = await ClaimTokenFingerprintCoreAsync(mine, cancellationToken).ConfigureAwait(false);

		if (string.Equals(recorded, mine, StringComparison.Ordinal))
		{
			return;
		}

		throw new InvalidOperationException(
			"The data-subject hashing key (or the registered hasher) has CHANGED since this database was " +
			"first used, so every pseudonymisation token it is keyed by would now be computed differently. " +
			"Startup is refused because continuing is silent and unrecoverable: an erasure would enumerate " +
			"no key handles and still sign a completion certificate, a legal-hold lookup would find nothing " +
			"so an erasure would proceed over data the law requires you to keep, and personal data already " +
			"encrypted would stop being decryptable. Restore the original " +
			$"{nameof(DataSubjectHashingOptions)}.{nameof(DataSubjectHashingOptions.Pepper)} and the original " +
			$"{nameof(IDataSubjectHasher)} registration, or migrate every token-keyed record to the new value " +
			"before starting. The hashing key is a permanent derivation parameter for the life of the data it " +
			"protects; it is not a credential to rotate.");
	}

	private async Task InitializeCoreAsync(CancellationToken cancellationToken)
	{
		// Initialization is cached, so its schema and fingerprint must survive caller rollback.
		// Ordinary data operations run after this scope restores the caller's ambient transaction.
		using var initializationScope = new TransactionScope(
			TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled);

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

		// LAST, and after the schema is known to exist, because it writes a row. Placed here rather than at
		// each operation because every operation already awaits this funnel: the 21 call sites are what make
		// "every token-bound statement happens-after the check" true by construction instead of by review.
		await VerifyTokenFingerprintAsync(cancellationToken).ConfigureAwait(false);
	}

	/// <summary>
	/// Verifies that the backing schema is one this store's statements can rely on, delegating to the
	/// type that owns that question.
	/// </summary>
	/// <remarks>
	/// Separate from this class on purpose. Compatibility is a different concern from data access: it
	/// reads the catalogue rather than the rows, it is answered once at startup rather than per call, and
	/// it is the half the provisioning scripts also answer -- so keeping the two definitions of
	/// "compatible" in one place is what stops them drifting apart.
	/// </remarks>
	/// <param name="cancellationToken">A token that cancels the catalogue reads.</param>
	/// <returns>A task that completes when the schema is verified.</returns>
	/// <exception cref="ErasureStoreNotProvisionedException">
	/// A required table is absent, or is present in a shape this store's statements cannot rely on.
	/// </exception>
	private Task VerifySchemaExistsAsync(CancellationToken cancellationToken) =>
		new PostgresErasureSchemaVerifier(_options).VerifyAsync(cancellationToken);

	/// <summary>
	/// The ledger's provenance values. Stored as text because the audience for this table is a compliance
	/// auditor reading rows directly, and a self-describing value needs no lookup to interpret.
	/// </summary>
	/// <remarks>
	/// Provenance is an EXPLICIT column rather than something inferred from a null request id. Deriving a fact
	/// from the absence of a value is the exact reasoning this ledger exists to remove, and it would be no more
	/// sound here than at a key backend. It is an audit attribute only: the read predicate never names it, so a
	/// row is a row whichever writer produced it.
	/// </remarks>
	private static class RecordedBy
	{
		/// <summary>An erasure this framework performed: staged before the destroy, recorded after it.</summary>
		public const string FrameworkErasure = "framework-erasure";

		/// <summary>A destruction the CALLER performed and asserted. Nothing here re-verified it.</summary>
		public const string CallerAssertion = "caller-assertion";
	}

	/// <summary>
	/// Indicates whether a Postgres error is a unique-constraint violation (SQLSTATE 23505).
	/// </summary>
	/// <remarks>
	/// Used as an exception filter so only this one condition is translated. A broad catch would report
	/// an unrelated failure - a dropped connection, a timeout, a check constraint - as a duplicate, which
	/// is worse than not translating at all: the caller would be told the row exists when it does not.
	/// </remarks>
	private static bool IsUniqueViolation(PostgresException ex)
		=> string.Equals(ex.SqlState, PostgresErrorCodes.UniqueViolation, StringComparison.Ordinal);

	private async Task CreateSchemaIfNotExistsAsync(CancellationToken cancellationToken)
	{
		var createSchemaSql = $@"CREATE SCHEMA IF NOT EXISTS ""{_options.SchemaName}""";

		var createRequestsTableSql = $@"
			CREATE TABLE IF NOT EXISTS {_options.FullRequestsTableName} (
				request_id UUID NOT NULL PRIMARY KEY,
				data_subject_id_hash VARCHAR(128) NOT NULL,
				id_type INT NOT NULL,
				-- The DEFAULT matches the shipped script for this table. Both provisioning paths guard on
				-- table existence, so whichever runs first silently wins and the other no-ops: a
				-- disagreement here hands two consumers of the same package different schemas, where one
				-- gets a not-null violation and the other gets the sentinel.
				tenant_id VARCHAR(64) COLLATE ""C"" NOT NULL DEFAULT '{TenantScope.UntenantedSentinel}',
				tenant_partition VARCHAR(64) COLLATE ""C"" NOT NULL,
				scope INT NOT NULL,
				legal_basis_v2 INT NOT NULL,
				external_reference VARCHAR(256) NULL,
				requested_by VARCHAR(256) NOT NULL,
				requested_at TIMESTAMPTZ NOT NULL,
				scheduled_execution_at TIMESTAMPTZ NULL,
				executed_at TIMESTAMPTZ NULL,
				completed_at TIMESTAMPTZ NULL,
				cancelled_at TIMESTAMPTZ NULL,
				cancellation_reason VARCHAR(1000) NULL,
				cancelled_by VARCHAR(256) NULL,
				status INT NOT NULL,
				keys_deleted INT NULL,
				records_affected INT NULL,
				certificate_id UUID NULL,
				error_message VARCHAR(2000) NULL,
				data_categories JSONB NULL,
				-- CUSTODY, on its own axis. The status column answers what HAPPENED to the erasure; these
				-- answer whether a process is currently responsible for it, which it could not express.
				-- Both nullable with no default, because an unclaimed row is the honest and correct
				-- reading of every row written before custody was tracked. The expiry is written and
				-- compared by the SERVER: a process-side instant would make the lapse a comparison
				-- between two machines' clocks, and a fast clock would hand a claimant a lease that had
				-- already expired. Added here AND in the packaged migration script, because this
				-- statement is a no-op against a table that already exists -- which is exactly why the
				-- schema verifier names both columns.
				claim_identity VARCHAR(64) COLLATE ""C"" NULL,
				claim_expires_at TIMESTAMPTZ NULL,
				-- WHAT THE ERASURE ESTABLISHED ABOUT EACH KEY HANDLE IT ENUMERATED, appended one entry per
				-- handle by the same statement that tests the claim. On the request row because it is the
				-- request's own record and is written under the request's claim. Added here AND in the
				-- packaged migration script, for the reason the custody columns are.
				handle_outcomes JSONB NULL,
				created_at TIMESTAMPTZ NOT NULL,
				updated_at TIMESTAMPTZ NOT NULL
			)";

		// The claim columns are meaningful only together: an identity with no expiry is a claim that can
		// never lapse, and an expiry with no identity is a lapse test nothing can be fenced against.
		// Stated as a constraint rather than a convention, because a constraint is what holds when a
		// later statement is written by somebody who has not read the comment above.
		var createRequestsClaimConstraintSql = $@"
			DO $$
			BEGIN
				IF NOT EXISTS (
					SELECT 1 FROM pg_constraint
					-- The identifier on the ADD below is QUOTED, and that is load-bearing rather than
					-- stylistic. Postgres folds an UNQUOTED identifier to lower case before storing it,
					-- while the literal this guard compares is not folded -- so for any table name
					-- carrying an upper-case letter the guard found nothing, the ADD then collided with
					-- the name already there, and a store that provisioned itself on first startup failed
					-- to open on the second. Quoting the ADD stops the folding, so both sides agree.
					-- Truncation needs nothing here: conname is of type name, so the literal is coerced
					-- to name and cut to 63 bytes by the same rule the ADD is, which is why a table name
					-- long enough to truncate the constraint name still matches.
					WHERE conname = 'ck_{_options.RequestsTableName}_claim_pairing'
					  AND conrelid = '{_options.FullRequestsTableName}'::regclass
				) THEN
					ALTER TABLE {_options.FullRequestsTableName}
						ADD CONSTRAINT ""ck_{_options.RequestsTableName}_claim_pairing""
						CHECK (
							(claim_identity IS NULL AND claim_expires_at IS NULL)
							OR (claim_identity IS NOT NULL AND claim_expires_at IS NOT NULL)
						);
				END IF;
			END $$";

		var createRequestsIndexesSql = $@"
			CREATE INDEX IF NOT EXISTS ix_{_options.RequestsTableName}_status
				ON {_options.FullRequestsTableName} (status, scheduled_execution_at);
			CREATE INDEX IF NOT EXISTS ix_{_options.RequestsTableName}_tenant
				ON {_options.FullRequestsTableName} (tenant_id, requested_at);
			CREATE INDEX IF NOT EXISTS ix_{_options.RequestsTableName}_subject
				ON {_options.FullRequestsTableName} (data_subject_id_hash)";

		var createCertificatesTableSql = $@"
			CREATE TABLE IF NOT EXISTS {_options.FullCertificatesTableName} (
				certificate_id UUID NOT NULL PRIMARY KEY,
				request_id UUID NOT NULL,
				data_subject_reference VARCHAR(256) NOT NULL,
				request_received_at TIMESTAMPTZ NOT NULL,
				completed_at TIMESTAMPTZ NOT NULL,
				method INT NOT NULL,
				summary JSONB NOT NULL,
				verification JSONB NOT NULL,
				legal_basis_v2 INT NOT NULL,
				signature VARCHAR(512) NOT NULL,
				retain_until TIMESTAMPTZ NOT NULL,
				-- Every remaining payload claim gets a column. The signature covers the payload WHOLE, so a
				-- field with nowhere to live here does not merely go missing on read -- the reassembled
				-- payload no longer matches what was signed, and the certificate reports as TAMPERED.
				-- exceptions is the Article 17(3) record of data lawfully RETAINED; losing it makes the
				-- certificate attest a more complete erasure than occurred.
				exceptions JSONB NOT NULL,
				generated_at TIMESTAMPTZ NOT NULL,
				version VARCHAR(16) NOT NULL,
				created_at TIMESTAMPTZ NOT NULL,
				-- The signed document, verbatim. The columns above are indexes for querying; this is what a
				-- read reconstructs the certificate from, so what comes back is what was signed whatever the
				-- engine's column types can express.
				-- TEXT, not JSONB: jsonb normalizes what it stores -- it reorders keys and rewrites numbers --
				-- so the bytes read back would not be the bytes written. These bytes are the ones the
				-- signature covers and nothing queries inside them, so they are stored exactly as produced.
				payload TEXT NOT NULL
			)";

		var createCertificatesIndexesSql = $@"
			CREATE INDEX IF NOT EXISTS ix_{_options.CertificatesTableName}_request
				ON {_options.FullCertificatesTableName} (request_id);
			CREATE INDEX IF NOT EXISTS ix_{_options.CertificatesTableName}_retain
				ON {_options.FullCertificatesTableName} (retain_until)";

		// THE LEDGER. A row here IS the statement that this generation's material was irreversibly destroyed by
		// an erasure this framework performed, and it is the sole basis on which a read may report a field as
		// erased.
		//
		// THE PRIMARY KEY IS THE PAIR (handle, generation), and this paragraph used to argue for the
		// GENERATION ALONE -- that it "is minted once and never reused, so one generation is one
		// destruction", with the handle riding along as an audit attribute and never a key component.
		// Every clause of that was true of the SHIPPED providers and none of it was enforced. A
		// generation is minted once BY EVERY PROVIDER WE SHIP; a consumer-supplied provider may DERIVE
		// one instead, and the parse accepts any 32 hex characters because it checks shape and not
		// entropy. Two distinct handles would then share one row, and one tenant's destruction would
		// answer for another tenant's live key.
		//
		// So the generation stays in the key, for the reason the old paragraph gave -- a row's existence
		// IS the destruction statement -- and the key_handle joins it, which makes the assumption
		// unnecessary rather than documented. Keying on the handle ALONE would be wrong for the reason
		// the old paragraph feared: it would drop a second destruction at one handle. The pair admits
		// many generations per handle and refuses two rows for one pair.
		var createDestroyedKeysTableSql = $@"
			CREATE TABLE IF NOT EXISTS {_options.FullDestroyedKeysTableName} (
				-- TEXT compared with the database's default collation would be wrong if that collation folded
				-- case: two distinct generations would read as one, and one destroyed generation would then
				-- answer for a different, LIVE one. The C collation compares byte-for-byte, matching the
				-- framework's ordinal comparison exactly.
				key_generation TEXT COLLATE ""C"" NOT NULL,
				-- NULLABLE: a destruction asserted by the CONSUMER has no erasure request to name. The HANDLE
				-- is not optional -- it is half the primary key, and a caller asserting a destruction knows
				-- what it destroyed.
				request_id UUID NULL,
				key_handle TEXT COLLATE ""C"" NOT NULL,
				destroyed_at TIMESTAMPTZ NOT NULL,
				-- WHO asserted the destruction, stated explicitly rather than inferred from the nulls above.
				-- Deriving a fact from a missing value is the reasoning this whole table exists to replace.
				recorded_by TEXT NOT NULL,
				-- THE PAIR, not the generation alone. The generation, because it is minted once and never
				-- reused, so a row's existence IS the destruction statement. The handle, because keying on the
				-- generation alone rests on an assumption nothing enforces -- that one generation identifies
				-- material uniquely across every handle -- which a consumer-supplied provider deriving its
				-- generations would break, giving two tenants' distinct keys one row.
				PRIMARY KEY (key_handle, key_generation)
			)";

		// The retry reads this table by request to learn which handles its earlier passes destroyed, and that
		// is no longer the primary key, so it needs its own index.
		var createDestroyedKeysIndexesSql = $@"
			CREATE INDEX IF NOT EXISTS ix_{_options.DestroyedKeysTableName}_request
				ON {_options.FullDestroyedKeysTableName} (request_id, key_handle)";

		// THE STAGING TABLE, written BEFORE the destruction, and deliberately NOT the ledger.
		//
		// The destruction destroys this write's own input: on every backend the framework supports the
		// generation identifier IS backend material, unreadable once the material is gone. So a crash between
		// destroying and recording is not a window a retry repairs -- the generation is gone, the record can
		// never be written, and the subject is left permanently undecryptable and permanently unreportable.
		// Staging first is what leaves a retry something to work from.
		//
		// It is a SECOND TABLE because between the stage and the destruction a staged row names LIVE material.
		// A predicate that could match it would report a live key as destroyed, which is the catastrophic
		// direction. One table with a nullable destroyed_at would make that a discipline -- one forgotten WHERE
		// clause away; two tables make it inexpressible, because a row's presence in the ledger is itself the
		// statement and there is no clause to forget.
		var createDestructionIntentsTableSql = $@"
			CREATE TABLE IF NOT EXISTS {_options.FullDestructionIntentsTableName} (
				request_id UUID NOT NULL,
				key_handle TEXT COLLATE ""C"" NOT NULL,
				key_generation TEXT COLLATE ""C"" NOT NULL,
				staged_at TIMESTAMPTZ NOT NULL,
				PRIMARY KEY (request_id, key_handle, key_generation)
			)";

		// THE MINT LEDGER: the handles the write path has intended to mint for a data subject, written
		// AHEAD of each mint. It is what makes an erasure's destruction set COMPLETE rather than DERIVED --
		// the declared retentions and the data inventory each answer which handles SHOULD exist, and a
		// handle neither implies is a key nothing destroys.
		var createMintedKeysTableSql = $@"
			CREATE TABLE IF NOT EXISTS {_options.FullMintedKeysTableName} (
				-- THE HANDLE ALONE IS THE KEY, which is the opposite choice from the destruction ledger
				-- above, for a reason rather than by inconsistency. Existence is a per-HANDLE fact here;
				-- a destruction is a per-GENERATION one. A handle minted, destroyed and minted again has
				-- one row throughout and that row stays true, so there is nothing to update and the row
				-- is immutable. A generation column would need updating after a re-mint, which makes the
				-- row mutable and rebuilds a create-or-rotate race one layer down.
				--
				-- The C collation is not stylistic. An erasure enumerates by (tenant_id,
				-- data_subject_id_hash) and the service compares handles ordinally; a database whose
				-- default collation folded case would let one owner's rows answer for another's, which
				-- is the cross-tenant direction this subsystem has already shipped once.
				key_handle TEXT COLLATE ""C"" NOT NULL,
				-- THE OWNER the data was encrypted under, stored verbatim, never an ambient value and
				-- never the storage partition. An erasure is filed by one actor and executed later by
				-- another, so the enumeration must join on the term the WRITE recorded.
				tenant_id TEXT COLLATE ""C"" NOT NULL,
				data_subject_id_hash TEXT COLLATE ""C"" NOT NULL,
				-- WHEN THE ROW WAS WRITTEN, which is BEFORE the key was created.
				intent_at TIMESTAMPTZ NOT NULL,
				-- WHEN THE KEY WAS CONFIRMED TO EXIST, and NULL until it was. The null is load-bearing
				-- rather than a default: between the row and the key, a write is invisible to both
				-- observables an erasure has -- the handle set has not changed and the material reads
				-- absent because it genuinely is not there yet -- so that state is indistinguishable from
				-- a writer that crashed and is safely ignorable. This column is what separates them, and
				-- an erasure that finds a null must report a concurrent write rather than certify.
				minted_at TIMESTAMPTZ NULL,
				-- WHEN THE INTENT WAS ABANDONED, and NULL unless it was. Set by a writer whose validation
				-- was refused, or by the erasure holding the subject's seal; cleared when a later writer
				-- records the intent again. A row with both instants null is a write in flight.
				abandoned_at TIMESTAMPTZ NULL,
				PRIMARY KEY (key_handle)
			)";

		// A database provisioned before the abandoned instant existed has the table without the column, and
		// CREATE TABLE IF NOT EXISTS will not add it.
		var addMintedKeysAbandonedSql = $@"
			ALTER TABLE {_options.FullMintedKeysTableName}
				ADD COLUMN IF NOT EXISTS abandoned_at TIMESTAMPTZ NULL";

		// THE SEAL AND THE EPOCH, one row per owner and data subject an erasure has ever sealed. A subject
		// with no row is unsealed at epoch zero, so the write path needs no row here to provision a key.
		var createSubjectSealsTableSql = $@"
			CREATE TABLE IF NOT EXISTS {_options.FullSubjectSealsTableName} (
				-- The same two terms the mint ledger is enumerated by, under the same collation, because
				-- every statement joins the two tables on them.
				tenant_id TEXT COLLATE ""C"" NOT NULL,
				data_subject_id_hash TEXT COLLATE ""C"" NOT NULL,
				-- Raised by one on every seal and never otherwise. A writer reads it with its intent and
				-- presents it when it validates, so a seal that came and went in between is seen.
				epoch BIGINT NOT NULL,
				-- The claim holding the seal, and NULL while unsealed. Set whether or not the lease below
				-- has lapsed: a lapse lets another erasure take the seal, it does not release it.
				sealed_by TEXT COLLATE ""C"" NULL,
				sealed_by_request UUID NULL,
				seal_expires_at TIMESTAMPTZ NULL,
				CONSTRAINT pk_{_options.SubjectSealsTableName} PRIMARY KEY (tenant_id, data_subject_id_hash)
			)";

		// A status write clears the seal its request holds, and finds it by the request.
		var createSubjectSealsIndexSql = $@"
			CREATE INDEX IF NOT EXISTS ix_{_options.SubjectSealsTableName}_request
				ON {_options.FullSubjectSealsTableName} (sealed_by_request)";

		// THE ENUMERATION INDEX, and the erasure cannot work without it: a handle is an opaque digest, so
		// (tenant_id, data_subject_id_hash) is the only key a subject's handles can be found by.
		var createMintedKeysIndexesSql = $@"
			CREATE INDEX IF NOT EXISTS ix_{_options.MintedKeysTableName}_subject
				ON {_options.FullMintedKeysTableName} (tenant_id, data_subject_id_hash)";

		// NO TENANT COLUMN, deliberately. The token function belongs to the process, not to a tenant: a
		// per-tenant fingerprint would record a rotated hashing key as correct for a tenant onboarded
		// after the rotation while every earlier tenant's records were already orphaned, and the check
		// would then pass forever on exactly the deployment where the damage is worst. Omitting the column
		// makes a tenant predicate inexpressible rather than merely unused.
		//
		// This must stay byte-for-byte equivalent in shape to the shipped provisioning script: the two are
		// separate provisioning surfaces for the same table, and a database created by one is verified by
		// the same contract as a database created by the other.
		var createTokenFingerprintTableSql = $@"
			CREATE TABLE IF NOT EXISTS {_options.FullTokenFingerprintTableName} (
				id TEXT NOT NULL,
				fingerprint TEXT NOT NULL,
				recorded_at TIMESTAMPTZ NOT NULL DEFAULT (now() AT TIME ZONE 'utc'),
				CONSTRAINT pk_{_options.TokenFingerprintTableName} PRIMARY KEY (id),
				CONSTRAINT ck_{_options.TokenFingerprintTableName}_not_blank CHECK (length(btrim(fingerprint)) > 0)
			)";

		// WRITE-ONCE, ENFORCED AT THE DATABASE. The claim is an insert-if-absent followed by a read, which
		// is sound only while a recorded fingerprint can never change: otherwise a process with the WRONG
		// key can overwrite the value and then match it, while the process with the RIGHT key refuses.
		// The framework grants itself no update path; this makes that true of an administrator too.
		var createTokenFingerprintGuardSql = $@"
			CREATE OR REPLACE FUNCTION ""{_options.SchemaName}"".{_options.TokenFingerprintTableName}_is_write_once()
			RETURNS TRIGGER LANGUAGE plpgsql AS $fn$
			BEGIN
				RAISE EXCEPTION 'The recorded data-subject token fingerprint is write-once and must never change or be removed. Changing it would let a process with the wrong hashing key proceed while a process with the right one is refused.';
			END;
			$fn$;

			DROP TRIGGER IF EXISTS trg_{_options.TokenFingerprintTableName}_write_once ON {_options.FullTokenFingerprintTableName};

			CREATE TRIGGER trg_{_options.TokenFingerprintTableName}_write_once
				BEFORE UPDATE OR DELETE ON {_options.FullTokenFingerprintTableName}
				FOR EACH ROW
				EXECUTE FUNCTION ""{_options.SchemaName}"".{_options.TokenFingerprintTableName}_is_write_once()";

		// ONE ROW PER DECLARED PAIR, insert-if-absent, NEVER updated on the advance path. A set-valued row
		// would make advancing a read-modify-write and therefore a lost update: two processes starting
		// together each read the set, each write their own union, and the first one's additions vanish.
		// Per-pair rows make the union form by construction.
		//
		// NO WRITE-ONCE TRIGGER HERE, and that is the difference from the fingerprint table above rather
		// than an omission. A declaration set legitimately GROWS, and a withdrawal must be able to
		// tombstone a row in place -- the tombstone OCCUPIES the key, which is what stops a later advance
		// resurrecting a withdrawn declaration.
		//
		// BOTH KEY TERMS CARRY AN EXPLICIT DETERMINISTIC COLLATION. The framework compares them ordinally,
		// so a database whose default folds case would collapse two distinct aggregate types onto one row
		// and the staleness comparison would report a declaration as recorded when a different one was.
		var createRetentionDeclarationsTableSql = $@"
			CREATE TABLE IF NOT EXISTS {_options.FullRetentionDeclarationsTableName} (
				tenant_id VARCHAR(64) COLLATE ""C"" NOT NULL,
				aggregate_type VARCHAR(512) COLLATE ""C"" NOT NULL,
				recorded_at TIMESTAMPTZ NOT NULL DEFAULT (now() AT TIME ZONE 'utc'),
				withdrawn_at TIMESTAMPTZ NULL,
				withdrawn_by VARCHAR(256) NULL,
				withdrawal_reason VARCHAR(1000) NULL,
				CONSTRAINT pk_{_options.RetentionDeclarationsTableName} PRIMARY KEY (tenant_id, aggregate_type),
				CONSTRAINT ck_{_options.RetentionDeclarationsTableName}_type_not_blank
					CHECK (length(btrim(aggregate_type)) > 0),
				CONSTRAINT ck_{_options.RetentionDeclarationsTableName}_withdrawal_complete
					CHECK ((withdrawn_at IS NULL AND withdrawn_by IS NULL AND withdrawal_reason IS NULL)
						OR (withdrawn_at IS NOT NULL AND withdrawn_by IS NOT NULL AND withdrawal_reason IS NOT NULL))
			)";

		// The read is by tenant, so the tenant's leading position in the key already serves it. Declared
		// anyway because the verifier asks which columns a read locates rows by, and a provider that
		// reordered the key would otherwise pass while every read scanned.
		var createRetentionDeclarationsIndexesSql = $@"
			CREATE INDEX IF NOT EXISTS ix_{_options.RetentionDeclarationsTableName}_tenant
				ON {_options.FullRetentionDeclarationsTableName} (tenant_id)";

		await using var connection = new NpgsqlConnection(_options.ConnectionString);
		await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

		_ = await connection.ExecuteAsync(new CommandDefinition(createSchemaSql, cancellationToken: cancellationToken, commandTimeout: _options.CommandTimeoutSeconds))
			.ConfigureAwait(false);
		_ = await connection.ExecuteAsync(new CommandDefinition(createRequestsTableSql, cancellationToken: cancellationToken, commandTimeout: _options.CommandTimeoutSeconds))
			.ConfigureAwait(false);
		// After the table, before the indexes: the constraint is additive, so it has to run against a
		// table this method may have just created OR may have found already there with the columns added
		// by the migration script. Both paths must end up carrying the same invariant.
		_ = await connection.ExecuteAsync(new CommandDefinition(createRequestsClaimConstraintSql, cancellationToken: cancellationToken, commandTimeout: _options.CommandTimeoutSeconds))
			.ConfigureAwait(false);
		_ = await connection.ExecuteAsync(new CommandDefinition(createRequestsIndexesSql, cancellationToken: cancellationToken, commandTimeout: _options.CommandTimeoutSeconds))
			.ConfigureAwait(false);
		_ = await connection.ExecuteAsync(new CommandDefinition(createCertificatesTableSql, cancellationToken: cancellationToken, commandTimeout: _options.CommandTimeoutSeconds))
			.ConfigureAwait(false);
		_ = await connection.ExecuteAsync(new CommandDefinition(createCertificatesIndexesSql, cancellationToken: cancellationToken, commandTimeout: _options.CommandTimeoutSeconds))
			.ConfigureAwait(false);
		_ = await connection.ExecuteAsync(new CommandDefinition(createDestroyedKeysTableSql, cancellationToken: cancellationToken, commandTimeout: _options.CommandTimeoutSeconds))
			.ConfigureAwait(false);
		_ = await connection.ExecuteAsync(new CommandDefinition(createDestroyedKeysIndexesSql, cancellationToken: cancellationToken, commandTimeout: _options.CommandTimeoutSeconds))
			.ConfigureAwait(false);
		_ = await connection.ExecuteAsync(new CommandDefinition(createDestructionIntentsTableSql, cancellationToken: cancellationToken, commandTimeout: _options.CommandTimeoutSeconds))
			.ConfigureAwait(false);
		_ = await connection.ExecuteAsync(new CommandDefinition(createMintedKeysTableSql, cancellationToken: cancellationToken, commandTimeout: _options.CommandTimeoutSeconds))
			.ConfigureAwait(false);
		_ = await connection.ExecuteAsync(new CommandDefinition(addMintedKeysAbandonedSql, cancellationToken: cancellationToken, commandTimeout: _options.CommandTimeoutSeconds))
			.ConfigureAwait(false);
		_ = await connection.ExecuteAsync(new CommandDefinition(createMintedKeysIndexesSql, cancellationToken: cancellationToken, commandTimeout: _options.CommandTimeoutSeconds))
			.ConfigureAwait(false);
		_ = await connection.ExecuteAsync(new CommandDefinition(createSubjectSealsTableSql, cancellationToken: cancellationToken, commandTimeout: _options.CommandTimeoutSeconds))
			.ConfigureAwait(false);
		_ = await connection.ExecuteAsync(new CommandDefinition(createSubjectSealsIndexSql, cancellationToken: cancellationToken, commandTimeout: _options.CommandTimeoutSeconds))
			.ConfigureAwait(false);
		_ = await connection.ExecuteAsync(new CommandDefinition(createTokenFingerprintTableSql, cancellationToken: cancellationToken, commandTimeout: _options.CommandTimeoutSeconds))
			.ConfigureAwait(false);
		_ = await connection.ExecuteAsync(new CommandDefinition(createTokenFingerprintGuardSql, cancellationToken: cancellationToken, commandTimeout: _options.CommandTimeoutSeconds))
			.ConfigureAwait(false);
		_ = await connection.ExecuteAsync(new CommandDefinition(createRetentionDeclarationsTableSql, cancellationToken: cancellationToken, commandTimeout: _options.CommandTimeoutSeconds))
			.ConfigureAwait(false);
		_ = await connection.ExecuteAsync(new CommandDefinition(createRetentionDeclarationsIndexesSql, cancellationToken: cancellationToken, commandTimeout: _options.CommandTimeoutSeconds))
			.ConfigureAwait(false);

		LogSchemaEnsured();
	}

	/// <summary>
	/// The owner terms of a mint-ledger row, read back to decide whether a conflicting insert agrees.
	/// </summary>
	[SuppressMessage("Performance", "CA1812:Avoid uninstantiated internal classes", Justification = "Dapper materializes this type.")]
	private sealed class MintedKeyOwnerRow
	{
		// ReSharper disable InconsistentNaming - Column names use snake_case
		public string tenant_id { get; init; } = string.Empty;

		public string data_subject_id_hash { get; init; } = string.Empty;
		// ReSharper restore InconsistentNaming
	}

	// Internal row classes for Dapper mapping - Postgres uses snake_case column names
	[SuppressMessage("Performance", "CA1812:Avoid uninstantiated internal classes", Justification = "Dapper materializes this type.")]
	private sealed class ErasureRequestRow
	{
		// ReSharper disable InconsistentNaming - Column names use snake_case
		public Guid request_id { get; init; }
		public string data_subject_id_hash { get; init; } = string.Empty;
		public int id_type { get; init; }
		public string? tenant_id { get; init; }

		/// <summary>The stored partition term, read back from its own column.</summary>
		/// <remarks>
		/// Nullable and checked in <c>ToStatus</c> rather than defaulted. A missing column would otherwise
		/// surface as the untenanted partition, which is a WRONG ANSWER that looks like a valid one -- the
		/// same silence this pair of fields exists to remove.
		/// </remarks>
		public string? tenant_partition { get; init; }
		public int scope { get; init; }
		public int legal_basis_v2 { get; init; }
		public string? external_reference { get; init; }
		public string requested_by { get; init; } = string.Empty;
		public DateTimeOffset requested_at { get; init; }
		public DateTimeOffset? scheduled_execution_at { get; init; }
		public DateTimeOffset? executed_at { get; init; }
		public DateTimeOffset? completed_at { get; init; }
		public DateTimeOffset? cancelled_at { get; init; }
		public string? cancellation_reason { get; init; }
		public string? cancelled_by { get; init; }
		public int status { get; init; }
		public int? keys_deleted { get; init; }
		public int? records_affected { get; init; }
		public Guid? certificate_id { get; init; }
		public string? error_message { get; init; }
		public DateTimeOffset updated_at { get; init; }

		/// <summary>The per-handle outcome array as stored, or null where a read does not select it.</summary>
		public string? handle_outcomes { get; init; }
		// ReSharper restore InconsistentNaming

		public ErasureStatus ToStatus() => new()
		{
			RequestId = request_id,
			DataSubjectIdHash = data_subject_id_hash,
			IdType = (DataSubjectIdType)id_type,
			TenantId = tenant_id is { Length: > 0 } storedOwner
				? storedOwner
				: throw new ErasureStoreNotProvisionedException(
					"The erasure request row carries no TenantId. The column is NOT NULL in the shipped "
					+ "schema and every query selects it, so an absent value means this row predates it or "
					+ "the query was narrowed. Refusing rather than assuming an owner: the owner is the term "
					+ "the per-subject key handle is composed from, so a substituted one names a different "
					+ "key and the erasure would destroy nothing while attesting completion."),
			TenantPartition = tenant_partition is { Length: > 0 } storedPartition
				? KeyedTenantPartition.FromStoredValue(storedPartition)
				: throw new ErasureStoreNotProvisionedException(
					"The erasure request row carries no TenantPartition. The column exists in the shipped "
					+ "schema and every query selects it, so an absent value means this row predates it or "
					+ "the query was narrowed. Refusing rather than assuming a partition: the wrong answer "
					+ "here either destroys a legally retained key or withholds an erasure."),
			Scope = (ErasureScope)scope,
			LegalBasis = (ErasureLegalBasis)legal_basis_v2,
			ExternalReference = external_reference,
			RequestedBy = requested_by,
			RequestedAt = requested_at,
			ScheduledExecutionAt = scheduled_execution_at,
			ExecutedAt = executed_at,
			CompletedAt = completed_at,
			CancelledAt = cancelled_at,
			CancellationReason = cancellation_reason,
			CancelledBy = cancelled_by,
			Status = (ErasureRequestStatus)status,
			KeysDeleted = keys_deleted,
			RecordsAffected = records_affected,
			CertificateId = certificate_id,
			ErrorMessage = error_message,
			UpdatedAt = updated_at,
			HandleOutcomes = ErasureHandleOutcomeJson.Read(handle_outcomes),
		};
	}

	[SuppressMessage("Performance", "CA1812:Avoid uninstantiated internal classes", Justification = "Dapper materializes this type.")]
	private sealed class CertificateRow
	{
		// ReSharper disable InconsistentNaming - Column names use snake_case
		public Guid certificate_id { get; init; }
		public Guid request_id { get; init; }
		public string data_subject_reference { get; init; } = string.Empty;
		public DateTimeOffset request_received_at { get; init; }
		public DateTimeOffset completed_at { get; init; }
		public int method { get; init; }
		public string summary { get; init; } = string.Empty;
		public string verification { get; init; } = string.Empty;
		public int legal_basis_v2 { get; init; }
		public string signature { get; init; } = string.Empty;
		public DateTimeOffset retain_until { get; init; }
		public string exceptions { get; init; } = "[]";
		public DateTimeOffset generated_at { get; init; }
		public string version { get; init; } = string.Empty;
		public string payload { get; init; } = string.Empty;
		// ReSharper restore InconsistentNaming

		// Restored WHOLE from the one column that holds the signed document. Deliberately not reassembled
		// from the indexed columns: a hand-written projection has to agree with the serializer forever, and
		// it cannot express a claim whose column type is narrower than the value -- which is how three of
		// this table's timestamps used to come back rounded.
		public ErasureCertificate ToCertificate() => new()
		{
			Payload = ErasureCertificateCanonicalizer.FromCanonicalJson(payload),
			Signature = signature
		};
	}
}
