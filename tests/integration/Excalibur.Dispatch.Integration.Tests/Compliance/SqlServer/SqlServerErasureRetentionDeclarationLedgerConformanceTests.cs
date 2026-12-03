// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Dapper;
using Microsoft.Data.SqlClient;

using Excalibur.Compliance;
using Excalibur.Compliance.SqlServer.Erasure;
using Excalibur.Testing.Conformance;


namespace Excalibur.Dispatch.Integration.Tests.Compliance.SqlServer;

/// <summary>
/// Derives the retention-declaration ledger contract against real SQL Server.
/// </summary>
/// <remarks>
/// <para>
/// <b>Never skip-gated, because the properties under test are SUBSTRATE behaviour.</b> Whether an
/// insert-if-absent is atomic, whether a duplicate is a no-op, whether a tombstone survives a later
/// advance and whether two types differing only in case are two rows are all answered by the engine and
/// its collation — a fake would answer them the way the fake's author expected, which is exactly the
/// agreement that makes a mocked lock worthless here.
/// </para>
/// <para>
/// The ledger and the withdrawal authority are constructed separately, over the same options, which is
/// also how a host gets them: the withdrawal authority is deliberately NOT part of the erasure store's
/// registration, so that withdrawing a declaration is not expressible by the code that deploys one.
/// </para>
/// <para>
/// The erasure store provisions the table, so this suite declares no DDL of its own. A fixture-declared
/// copy of a shipped table is the drift this subsystem has already paid for; letting the store own its
/// own DDL makes that divergence inexpressible here.
/// </para>
/// </remarks>
[Collection(ContainerCollections.SqlServer)]
[Trait(TraitNames.Pattern, "STORE")]
[Trait("Infrastructure", TestInfrastructure.SqlServer)]
[Trait(TraitNames.Category, TestCategories.Integration)]
[Trait(TraitNames.Component, TestComponents.Compliance)]
public sealed class SqlServerErasureRetentionDeclarationLedgerConformanceTests
	: ErasureRetentionDeclarationLedgerConformanceTestKit, IAsyncLifetime
{
	private readonly SqlServerFixture _fixture;
	private readonly string _suffix = $"Rdl{Guid.NewGuid():N}"[..16];

	public SqlServerErasureRetentionDeclarationLedgerConformanceTests(SqlServerFixture fixture) =>
		_fixture = fixture;

	/// <summary>
	/// Provisions the table once, through the erasure store's own path, before any arm runs.
	/// </summary>
	/// <returns>A task that completes when the schema exists.</returns>
	public async ValueTask InitializeAsync()
	{
		var store = new SqlServerErasureStore(
			Microsoft.Extensions.Options.Options.Create(StoreOptions(autoCreateSchema: true)),
			ConformanceDataSubjectHasher.Instance,
			EnabledTestLogger.Create<SqlServerErasureStore>(),
			TenantContextHolder.AmbientContext,
			tenantContextOptions: Microsoft.Extensions.Options.Options.Create(new TenantContextOptions()));

		// Any funnelled read provisions the schema. Asking for a status is the cheapest one.
		_ = await store.GetStatusAsync(Guid.NewGuid(), TestContext.Current.CancellationToken);
		store.Dispose();
	}

	/// <inheritdoc />
	public ValueTask DisposeAsync() => ValueTask.CompletedTask;

	/// <inheritdoc />
	protected override IErasureRetentionDeclarationLedger CreateLedger() =>
		new SqlServerErasureRetentionDeclarationLedger(Microsoft.Extensions.Options.Options.Create(StoreOptions(autoCreateSchema: false)));

	/// <inheritdoc />
	protected override IErasureRetentionWithdrawalAuthority CreateWithdrawalAuthority() =>
		new SqlServerErasureRetentionWithdrawalAuthority(Microsoft.Extensions.Options.Options.Create(StoreOptions(autoCreateSchema: false)));

	private SqlServerErasureStoreOptions StoreOptions(bool autoCreateSchema) =>
		new()
		{
			ConnectionString = _fixture.ConnectionString,
			SchemaName = "compliance",

			// PascalCase deliberately: SQL Server does not fold unquoted identifiers, and matching that
			// convention is part of what distinguishes this fixture from its Postgres sibling.
			RequestsTableName = $"ErasureRequests{_suffix}",
			CertificatesTableName = $"ErasureCertificates{_suffix}",
			DestroyedKeysTableName = $"ErasureDestroyedKeys{_suffix}",
			DestructionIntentsTableName = $"ErasureDestructionIntents{_suffix}",
			MintedKeysTableName = $"ErasureMintedKeys{_suffix}",
			TokenFingerprintTableName = $"ErasureTokenFingerprint{_suffix}",
			RetentionDeclarationsTableName = $"ErasureRetentionDeclarations{_suffix}",
			CommandTimeoutSeconds = 30,
			AutoCreateSchema = autoCreateSchema
		};

	[Theory]
	[InlineData("retention-tenant", "retention-tenant ")]
	[InlineData("retention-tenant ", "retention-tenant")]
	[InlineData("__untenanted__", "__untenanted__ ")]
	[InlineData("__untenanted__ ", "__untenanted__")]
	public async Task PreserveExactTenantDeclarationAndWithdrawal(string owner, string neighbor)
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		var ledger = CreateLedger();
		var authority = CreateWithdrawalAuthority();
		var ownKey = new DeclaredRetentionKey(owner, "Invoice");
		var neighborKey = new DeclaredRetentionKey(neighbor, "Invoice");
		await ledger.RecordDeclaredRetentionsAsync([ownKey], cancellationToken);
		(await ledger.ListDeclaredRetentionsAsync(neighbor, cancellationToken)).ShouldBeEmpty();
		(await authority.WithdrawDeclaredRetentionAsync(neighborKey, "foreign", "must not withdraw", cancellationToken))
			.ShouldBe(RetentionWithdrawalOutcome.NotDeclared);
		await ledger.RecordDeclaredRetentionsAsync([neighborKey], cancellationToken);
		(await authority.WithdrawDeclaredRetentionAsync(neighborKey, "neighbor-admin", "approved", cancellationToken))
			.ShouldBe(RetentionWithdrawalOutcome.Withdrawn);
		(await ledger.ListDeclaredRetentionsAsync(owner, cancellationToken)).ShouldHaveSingleItem().IsWithdrawn.ShouldBeFalse();
		await ledger.RecordDeclaredRetentionsAsync([ownKey, neighborKey], cancellationToken);
		(await ledger.ListDeclaredRetentionsAsync(neighbor, cancellationToken)).ShouldHaveSingleItem().IsWithdrawn.ShouldBeTrue();
		(await authority.WithdrawDeclaredRetentionAsync(ownKey, "owner-admin", "approved", cancellationToken))
			.ShouldBe(RetentionWithdrawalOutcome.Withdrawn);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task PreserveMaximumLengthAndExactTypeIdentity(bool shippedSchema)
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		var options = StoreOptions(autoCreateSchema: false);
		if (shippedSchema)
		{
			await ShippedComplianceSchema.EnsureCreatedAsync(_fixture.ConnectionString, cancellationToken);
			options.RetentionDeclarationsTableName = "ErasureRetentionDeclarations";
		}

		var ledger = new SqlServerErasureRetentionDeclarationLedger(Microsoft.Extensions.Options.Options.Create(options));
		var authority = new SqlServerErasureRetentionWithdrawalAuthority(Microsoft.Extensions.Options.Options.Create(options));
		var tenant = Guid.NewGuid().ToString("N") + new string('t', 32);
		var type = new string('a', 511);
		var key = new DeclaredRetentionKey(tenant, type);
		var padded = new DeclaredRetentionKey(tenant, type + " ");
		await ledger.RecordDeclaredRetentionsAsync([key, padded], cancellationToken);
		(await ledger.ListDeclaredRetentionsAsync(tenant, cancellationToken)).Count.ShouldBe(2);
		(await authority.WithdrawDeclaredRetentionAsync(padded, "admin", "approved", cancellationToken))
			.ShouldBe(RetentionWithdrawalOutcome.Withdrawn);
		var rows = await ledger.ListDeclaredRetentionsAsync(tenant, cancellationToken);
		rows.Single(row => row.Declaration == key).IsWithdrawn.ShouldBeFalse();
		rows.Single(row => row.Declaration == padded).IsWithdrawn.ShouldBeTrue();
	}

	[Fact]
	public async Task RejectAnUnrelatedUniqueCollisionAndStillRecordLaterDeclarations()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		var options = StoreOptions(autoCreateSchema: false);
		var ledger = CreateLedger();
		await ledger.RecordDeclaredRetentionsAsync([new DeclaredRetentionKey("owner", "Invoice")], cancellationToken);
		await using var connection = new SqlConnection(_fixture.ConnectionString);
		await connection.OpenAsync(cancellationToken);
		await connection.ExecuteAsync(new CommandDefinition(
			$"CREATE UNIQUE INDEX [UnrelatedTypeIdentity] ON {options.FullRetentionDeclarationsTableName} ([AggregateType])",
			cancellationToken: cancellationToken));
		await Should.ThrowAsync<InvalidOperationException>(() => ledger.RecordDeclaredRetentionsAsync(
			[new DeclaredRetentionKey("neighbor", "Invoice"), new DeclaredRetentionKey("neighbor", "Receipt")], cancellationToken));
		var rows = await ledger.ListDeclaredRetentionsAsync("neighbor", cancellationToken);
		rows.ShouldHaveSingleItem().Declaration.AggregateType.ShouldBe("Receipt");
	}

	[Fact]
	public async Task PreserveTheFirstWithdrawalActorUnderConcurrentWithdrawals()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		var key = new DeclaredRetentionKey("concurrent", "Invoice");
		await CreateLedger().RecordDeclaredRetentionsAsync([key], cancellationToken);
		var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(async index =>
			(index, outcome: await CreateWithdrawalAuthority().WithdrawDeclaredRetentionAsync(
				key, $"actor-{index}", $"reason-{index}", cancellationToken))));
		var winner = results.Single(result => result.outcome == RetentionWithdrawalOutcome.Withdrawn).index;
		results.Count(result => result.outcome == RetentionWithdrawalOutcome.AlreadyWithdrawn).ShouldBe(7);
		await using var connection = new SqlConnection(_fixture.ConnectionString);
		await connection.OpenAsync(cancellationToken);
		var options = StoreOptions(autoCreateSchema: false);
		var actor = await connection.QuerySingleAsync<string>(new CommandDefinition(
			$"SELECT [WithdrawnBy] FROM {options.FullRetentionDeclarationsTableName} WHERE [TenantId] = @TenantId",
			new { key.TenantId }, cancellationToken: cancellationToken));
		actor.ShouldBe($"actor-{winner}");
		await CreateLedger().RecordDeclaredRetentionsAsync([key], cancellationToken);
		(await CreateLedger().ListDeclaredRetentionsAsync(key.TenantId, cancellationToken)).ShouldHaveSingleItem().IsWithdrawn.ShouldBeTrue();
	}

	[Fact]
	public async Task ClassifyConcurrentFirstAdmissionAndWithdrawalConsistently()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		for (var index = 0; index < 16; index++)
		{
			var key = new DeclaredRetentionKey($"admission-{index}", "Invoice");
			var admission = CreateLedger().RecordDeclaredRetentionsAsync([key], cancellationToken);
			var withdrawal = CreateWithdrawalAuthority().WithdrawDeclaredRetentionAsync(key, "admin", "approved", cancellationToken);
			await Task.WhenAll(admission, withdrawal);
			var outcome = await withdrawal;
			outcome.ShouldNotBe(RetentionWithdrawalOutcome.AlreadyWithdrawn);
			var row = (await CreateLedger().ListDeclaredRetentionsAsync(key.TenantId, cancellationToken)).ShouldHaveSingleItem();
			row.IsWithdrawn.ShouldBe(outcome == RetentionWithdrawalOutcome.Withdrawn);
		}
	}

	[Theory]
	[InlineData("missing-key")]
	[InlineData("ignore-duplicates")]
	[InlineData("fake-length")]
	[InlineData("spoofed-function-name")]
	public async Task RejectMalformedRetentionIdentityAtInitialization(string defect)
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		var options = StoreOptions(autoCreateSchema: false);
		await using var connection = new SqlConnection(_fixture.ConnectionString);
		await connection.OpenAsync(cancellationToken);
		await connection.ExecuteAsync(new CommandDefinition(
			$"ALTER TABLE {options.FullRetentionDeclarationsTableName} DROP CONSTRAINT [UQ_{options.RetentionDeclarationsTableName}_Identity]",
			cancellationToken: cancellationToken));
		if (defect == "fake-length")
		{
			await connection.ExecuteAsync(new CommandDefinition(
				$"ALTER TABLE {options.FullRetentionDeclarationsTableName} DROP COLUMN [TenantIdLength]; "
				+ $"ALTER TABLE {options.FullRetentionDeclarationsTableName} ADD [TenantIdLength] AS CONVERT(INT, 1) PERSISTED NOT NULL",
				cancellationToken: cancellationToken));
		}

		if (defect == "spoofed-function-name")
		{
			await connection.ExecuteAsync(new CommandDefinition(
				$"ALTER TABLE {options.FullRetentionDeclarationsTableName} DROP COLUMN [TenantIdLength]; "
				+ $"ALTER TABLE {options.FullRetentionDeclarationsTableName} ADD [datalengthTenantId] INT NOT NULL DEFAULT 0; "
				+ $"ALTER TABLE {options.FullRetentionDeclarationsTableName} ADD [TenantIdLength] AS ([datalengthTenantId]) PERSISTED NOT NULL",
				cancellationToken: cancellationToken));
		}

		if (defect != "missing-key")
		{
			var ignoreDuplicates = defect == "ignore-duplicates" ? " WITH (IGNORE_DUP_KEY = ON)" : string.Empty;
			await connection.ExecuteAsync(new CommandDefinition(
				$"CREATE UNIQUE NONCLUSTERED INDEX [MalformedIdentity] ON {options.FullRetentionDeclarationsTableName} "
				+ $"([TenantId], [TenantIdLength], [AggregateType], [AggregateTypeLength]){ignoreDuplicates}",
				cancellationToken: cancellationToken));
		}

		using var store = new SqlServerErasureStore(
			Microsoft.Extensions.Options.Options.Create(options), ConformanceDataSubjectHasher.Instance,
			EnabledTestLogger.Create<SqlServerErasureStore>(), TenantContextHolder.AmbientContext,
			tenantContextOptions: Microsoft.Extensions.Options.Options.Create(new TenantContextOptions()));
		await Should.ThrowAsync<ErasureStoreNotProvisionedException>(
			() => store.GetStatusAsync(Guid.NewGuid(), cancellationToken));
	}

	#region Advance

	[Fact]
	public Task RecordDeclaredRetentionsAsync_RecordingTheSamePairTwice_ShouldBeANoOp_Test() =>
		RecordDeclaredRetentionsAsync_RecordingTheSamePairTwice_ShouldBeANoOp();

	[Fact]
	public Task RecordDeclaredRetentionsAsync_WithAnAlreadyRecordedPairFirst_ShouldStillRecordTheRest_Test() =>
		RecordDeclaredRetentionsAsync_WithAnAlreadyRecordedPairFirst_ShouldStillRecordTheRest();

	[Fact]
	public Task RecordDeclaredRetentionsAsync_ShouldNotResurrectAWithdrawnDeclaration_Test() =>
		RecordDeclaredRetentionsAsync_ShouldNotResurrectAWithdrawnDeclaration();

	[Fact]
	public Task RecordDeclaredRetentionsAsync_ShouldTreatTypesDifferingOnlyInCaseAsDistinct_Test() =>
		RecordDeclaredRetentionsAsync_ShouldTreatTypesDifferingOnlyInCaseAsDistinct();

	[Fact]
	public Task RecordDeclaredRetentionsAsync_WithNoDeclarations_ShouldRecordNothing_Test() =>
		RecordDeclaredRetentionsAsync_WithNoDeclarations_ShouldRecordNothing();

	[Fact]
	public Task RecordDeclaredRetentionsAsync_WhenOnePairCannotBeRecorded_ShouldRecordTheRestAndFail_Test() =>
		RecordDeclaredRetentionsAsync_WhenOnePairCannotBeRecorded_ShouldRecordTheRestAndFail();

	#endregion Advance

	#region Read

	[Fact]
	public Task ListDeclaredRetentionsAsync_ShouldReturnOnlyTheRequestedTenantsDeclarations_Test() =>
		ListDeclaredRetentionsAsync_ShouldReturnOnlyTheRequestedTenantsDeclarations();

	#endregion Read

	#region Withdrawal

	[Fact]
	public Task WithdrawDeclaredRetentionAsync_ShouldTombstoneRatherThanDelete_Test() =>
		WithdrawDeclaredRetentionAsync_ShouldTombstoneRatherThanDelete();

	[Fact]
	public Task WithdrawDeclaredRetentionAsync_ShouldDistinguishRepeatFromNeverDeclared_Test() =>
		WithdrawDeclaredRetentionAsync_ShouldDistinguishRepeatFromNeverDeclared();

	#endregion Withdrawal

	#region Suite Wiring

	/// <summary>
	/// Fails if this suite stops exposing any arm the kit declares.
	/// </summary>
	/// <remarks>
	/// An arm nobody wires never executes, and an arm that never executes cannot fail — in the results it
	/// is indistinguishable from one that passed.
	/// </remarks>
	[Fact]
	public Task ConformanceSuite_ShouldWireEveryArm_Test() => ConformanceSuite_ShouldWireEveryArm();

	#endregion Suite Wiring
}
