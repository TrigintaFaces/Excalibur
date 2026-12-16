// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Security.Cryptography;

using Dapper;

using Excalibur.Compliance;
using Excalibur.Compliance.Encryption;
using Excalibur.Compliance.SqlServer;
using Excalibur.Dispatch.Integration.Tests.Compliance.Fixtures;

using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;

using SqlServerContainerFixture = Excalibur.Dispatch.Integration.Tests.Compliance.Fixtures.SqlServerContainerFixture;

namespace Excalibur.Dispatch.Integration.Tests.Compliance.SqlServer;

/// <summary>
/// Binds the shipped key-escrow schema to the key path a cloud KMS or an HSM can actually serve: one that
/// wraps a locally generated data key and never exports key bytes.
/// </summary>
/// <remarks>
/// <para>
/// THE FIXTURE IS THE WHOLE ARM, and the sibling suites show why. Every other escrow suite either fakes the
/// encryption provider outright or drives a key service that exports raw key material, and on such a service
/// an escrow row which drops its wrapped data key recovers perfectly -- the reader simply asks the service
/// for the bytes again. A material-exporting fixture therefore only ever constructs the state in which the
/// correct and the defective schema agree, which is why this defect shipped under a green suite.
/// </para>
/// <para>
/// <see cref="WrapOnlyKeyService"/> implements <see cref="IKeyWrappingProvider"/> and deliberately does NOT
/// implement the internal key-material interface. On such a deployment the data encryption key exists in
/// exactly one place after the write, which is the escrow row, so a row that does not carry it is an escrow
/// written successfully that can never be recovered.
/// </para>
/// <para>
/// The failure ordering is why this needs a suite of its own rather than a line in a round-trip test. The
/// escrow write succeeds and reports a receipt; the loss is discovered at recovery, which is the one moment
/// escrow exists to survive and the one moment nothing can be done about it.
/// </para>
/// <para>
/// There are TWO round trips through the master key service in this path and both had to be fixed: the
/// escrowed key itself, read back when a custodian batch is wrapped, and the outer layer of that batch wrap,
/// read back at recovery. The second is unreachable until the first works, so an arm that only reached the
/// first would have reported the path fixed with the recovery half still broken.
/// </para>
/// <para>
/// Real SQL Server via TestContainers against the SHIPPED script with DEFAULT options, never a mock and
/// never skipped: a column that does not exist is a server-side defect and a fake connection reproduces
/// none of it.
/// </para>
/// </remarks>
[Collection(SqlServerTestCollection.Name)]
[Trait("Category", TestCategories.Integration)]
[Trait("Component", "Compliance")]
[Trait("Database", "SqlServer")]
public sealed class AnEscrowSealedByAWrappingOnlyKeyServiceShould : IAsyncLifetime
{
	private readonly SqlServerContainerFixture _fixture;

	// The key that never leaves the service. Static on purpose: two key-service instances over the same
	// key is the restart case, and surviving a restart is the whole point of an escrow.
	private static readonly byte[] ServiceHeldKey = Convert.FromHexString(
		"00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff");

	public AnEscrowSealedByAWrappingOnlyKeyServiceShould(SqlServerContainerFixture fixture) =>
		_fixture = fixture;

	public async ValueTask InitializeAsync()
	{
		// The provisioning step IS part of what is under test: a consumer runs these scripts and nothing else.
		await ShippedKeyEscrowSchema.EnsureCreatedAsync(_fixture.ConnectionString, CancellationToken.None);

		// Idempotent, and run per arm on purpose: the upgrade arm below reconstructs the pre-migration shape
		// in these shared tables, so every other arm starts from the migrated shape whatever order they run
		// in, and a failure inside that arm cannot leave the schema broken for the suites after it.
		await ShippedKeyEscrowSchema.ApplyShippedScriptAsync(
			"013_AddKeyEscrowWrappedDataKey.sql", _fixture.ConnectionString, CancellationToken.None);
	}

	public ValueTask DisposeAsync() => default;

	/// <summary>
	/// LIVENESS, and the arm that fails on the defect: recover an escrowed key through a FRESH service and a
	/// FRESH key service, so the stored row is the only thing that crosses the boundary.
	/// </summary>
	[Fact]
	public async Task Recover_the_original_material_through_a_fresh_service_over_the_same_key_service()
	{
		_fixture.DockerAvailable.ShouldBeTrue(
			"an escrow on a wrapping-only key service is a real-SqlServer invariant — never skipped.");

		var keyId = $"wraponly-liveness-{Guid.NewGuid():N}";
		var keyMaterial = RandomNumberGenerator.GetBytes(32);

		RecoveryToken combined;
		using (var writerKeyService = new WrapOnlyKeyService())
		using (var writer = Build(writerKeyService))
		{
			_ = await writer.BackupKeyAsync(keyId, keyMaterial, null, CancellationToken.None);

			// Wrapping the custodian batch reads the escrowed key back through the master key service. That
			// is the FIRST of the two round trips and the one that fails first on the defect.
			var tokens = await writer.GenerateRecoveryTokensAsync(
				keyId, custodianCount: 5, threshold: 3, null, CancellationToken.None);

			combined = RecoveryToken.Combine(tokens.Take(3));
		}

		// A brand-new service AND a brand-new key service: nothing from the writing process survives except
		// the rows. Recovery strips the outer layer, which is the SECOND round trip.
		using var readerKeyService = new WrapOnlyKeyService();
		using var reader = Build(readerKeyService);

		var recovered = await reader.RecoverKeyAsync(keyId, combined, CancellationToken.None);

		recovered.ToArray().ShouldBe(keyMaterial,
			"a key escrowed on a key service that only wraps must come back byte-for-byte — the wrapped data "
			+ "key is the only surviving copy, so an escrow row without it is unrecoverable by anything");
	}

	/// <summary>
	/// The wrapped data key is actually in the rows, both tables, rather than having survived in memory.
	/// </summary>
	/// <remarks>
	/// Stated separately because the liveness arm above would also pass if the key had been cached anywhere
	/// in the process, which is precisely the mistake that makes this class of defect invisible. Both tables
	/// are asserted: the two round trips persist to different tables, and fixing one leaves the other broken.
	/// </remarks>
	[Fact]
	public async Task Persist_the_wrapped_data_key_in_both_the_escrow_row_and_the_batch_wrap_row()
	{
		_fixture.DockerAvailable.ShouldBeTrue(
			"persistence of the wrapped data key is a real-SqlServer invariant — never skipped.");

		var keyId = $"wraponly-columns-{Guid.NewGuid():N}";

		using var keyService = new WrapOnlyKeyService();
		using var service = Build(keyService);

		_ = await service.BackupKeyAsync(
			keyId, RandomNumberGenerator.GetBytes(32), null, CancellationToken.None);

		using var connection = _fixture.CreateDbConnection();

		var escrow = await connection.QuerySingleAsync<StoredWrap>(
			@"SELECT WrappedKeyBlob AS Blob, WrappingKeyId AS WrappingKeyId, WrappingAlgorithm AS Algorithm
			  FROM [compliance].[KeyEscrow] WHERE KeyId = @KeyId",
			new { KeyId = keyId });

		_ = escrow.Blob.ShouldNotBeNull(
			"the escrow row must carry the wrapped data key: on a wrapping-only key service there is no "
			+ "other copy of it anywhere");
		escrow.Blob.Length.ShouldBeGreaterThan(0);

		// The identity is separately droppable and separately load-bearing: the provider branches on it to
		// resolve the key version that performed the wrap rather than whichever is current at read time, so
		// a row carrying the blob and losing the identity unwraps against the wrong version after a rotation.
		escrow.WrappingKeyId.ShouldNotBeNullOrEmpty(
			"the wrapping key identity resolves the version that wrapped, so it is not decoration");
		escrow.Algorithm.ShouldBe("test-aes-gcm");

		var escrowId = await connection.QuerySingleAsync<string>(
			"SELECT EscrowId FROM [compliance].[KeyEscrow] WHERE KeyId = @KeyId", new { KeyId = keyId });

		_ = await service.GenerateRecoveryTokensAsync(
			keyId, custodianCount: 3, threshold: 2, null, CancellationToken.None);

		var wrap = await connection.QuerySingleAsync<StoredWrap>(
			@"SELECT OuterWrappedKeyBlob AS Blob, OuterWrappingKeyId AS WrappingKeyId,
					 OuterWrappingAlgorithm AS Algorithm
			  FROM [compliance].[KeyEscrowWrap] WHERE EscrowId = @EscrowId",
			new { EscrowId = escrowId });

		_ = wrap.Blob.ShouldNotBeNull(
			"the batch wrap row must carry the outer layer's wrapped data key: without it recovery cannot "
			+ "strip the outer layer however complete the custodian quorum is");
		wrap.Blob.Length.ShouldBeGreaterThan(0);
		wrap.WrappingKeyId.ShouldNotBeNullOrEmpty();
	}

	/// <summary>
	/// The liveness twin for the ABSENT case: a key service that exports material records no wrapped key and
	/// still round-trips.
	/// </summary>
	/// <remarks>
	/// Without this arm an implementation that demanded a wrapped key unconditionally, or that wrote a
	/// zero-length blob rather than a NULL, would satisfy every arm above and break every deployment driving
	/// a key service that exports raw key material. The NULL is also the discriminator the read path uses to
	/// choose between the two schemes, so asserting it is asserting the contract and not the formatting.
	/// </remarks>
	[Fact]
	public async Task Record_no_wrapped_key_and_still_recover_when_the_key_service_exports_material()
	{
		_fixture.DockerAvailable.ShouldBeTrue(
			"the exported-material path is a real-SqlServer invariant — never skipped.");

		var keyId = $"wraponly-twin-{Guid.NewGuid():N}";
		var keyMaterial = RandomNumberGenerator.GetBytes(32);

		using var materialKeyService = new InMemoryKeyManagementProvider(
			NullLogger<InMemoryKeyManagementProvider>.Instance,
			new InMemoryKeyManagementOptions { AutoGenerateDefaultKey = true });
		using var service = Build(materialKeyService);

		_ = await service.BackupKeyAsync(keyId, keyMaterial, null, CancellationToken.None);

		using var connection = _fixture.CreateDbConnection();
		var blob = await connection.QuerySingleAsync<byte[]?>(
			"SELECT WrappedKeyBlob FROM [compliance].[KeyEscrow] WHERE KeyId = @KeyId", new { KeyId = keyId });

		blob.ShouldBeNull(
			"a key service that exports material wraps nothing, so the column must be NULL rather than an "
			+ "empty blob: NULL is what selects the exported-material read path");

		var tokens = await service.GenerateRecoveryTokensAsync(
			keyId, custodianCount: 3, threshold: 2, null, CancellationToken.None);

		var recovered = await service.RecoverKeyAsync(
			keyId, RecoveryToken.Combine(tokens.Take(2)), CancellationToken.None);

		recovered.ToArray().ShouldBe(keyMaterial,
			"the exported-material path must keep working: it is what a development or on-premises "
			+ "deployment uses");
	}

	/// <summary>
	/// The UPGRADE path: a database provisioned from the create script as it shipped in an earlier release
	/// gains the columns from the migration script, and then recovers.
	/// </summary>
	/// <remarks>
	/// <para>
	/// This arm exists because the create script is guarded on the TABLE existing, so re-running the current
	/// one against a database provisioned earlier adds no columns and reports success. Without the migration
	/// a consumer who already applied the create script has an escrow store whose next write fails on an
	/// invalid column name — so the migration is the only thing standing between them and that, and an
	/// unexercised migration is a repair nobody has performed.
	/// </para>
	/// <para>
	/// The earlier shape is reconstructed by DROPPING the columns rather than by a hand-written CREATE, so
	/// the arm cannot drift from the shipped create script the way a second copy of the DDL would. The
	/// migration is loaded from the shipped file by name, so what runs here is the statement a consumer runs.
	/// </para>
	/// </remarks>
	[Fact]
	public async Task Gain_its_wrapped_key_columns_from_the_migration_when_provisioned_before_they_existed()
	{
		_fixture.DockerAvailable.ShouldBeTrue(
			"the escrow upgrade path is a real-SqlServer invariant — never skipped.");

		using (var connection = _fixture.CreateDbConnection())
		{
			// Reconstruct the pre-upgrade shape. Guarded so the arm is re-runnable.
			_ = await connection.ExecuteAsync(
				@"IF EXISTS (SELECT 1 FROM sys.columns
							 WHERE object_id = OBJECT_ID(N'[compliance].[KeyEscrow]') AND name = N'WrappedKeyBlob')
					ALTER TABLE [compliance].[KeyEscrow]
						DROP COLUMN WrappedKeyBlob, WrappingKeyId, WrappingAlgorithm;
				  IF EXISTS (SELECT 1 FROM sys.columns
							 WHERE object_id = OBJECT_ID(N'[compliance].[KeyEscrowWrap]') AND name = N'OuterWrappedKeyBlob')
					ALTER TABLE [compliance].[KeyEscrowWrap]
						DROP COLUMN OuterWrappedKeyBlob, OuterWrappingKeyId, OuterWrappingAlgorithm;");

			// CONTROL — the reconstruction actually removed them. Without this the arm would pass against a
			// database that still had the columns, which is to say it would never have tested the migration.
			var remaining = await connection.QuerySingleAsync<int>(
				@"SELECT COUNT(*) FROM sys.columns
				  WHERE (object_id = OBJECT_ID(N'[compliance].[KeyEscrow]')
						 AND name IN (N'WrappedKeyBlob', N'WrappingKeyId', N'WrappingAlgorithm'))
					 OR (object_id = OBJECT_ID(N'[compliance].[KeyEscrowWrap]')
						 AND name IN (N'OuterWrappedKeyBlob', N'OuterWrappingKeyId', N'OuterWrappingAlgorithm'))");

			remaining.ShouldBe(0, "the pre-upgrade shape was not reconstructed, so this arm measured nothing");
		}

		// Re-running the CREATE script changes nothing, which is the whole reason a migration is owed.
		await ShippedKeyEscrowSchema.EnsureCreatedAsync(_fixture.ConnectionString, CancellationToken.None);

		using (var connection = _fixture.CreateDbConnection())
		{
			var afterCreate = await connection.QuerySingleAsync<int>(
				@"SELECT COUNT(*) FROM sys.columns
				  WHERE object_id = OBJECT_ID(N'[compliance].[KeyEscrow]') AND name = N'WrappedKeyBlob'");

			afterCreate.ShouldBe(0,
				"the create script is guarded on the table existing, so it must NOT be the thing that "
				+ "repairs an earlier database — if it were, the migration would be unnecessary and this "
				+ "arm's premise would be wrong");
		}

		await ShippedKeyEscrowSchema.ApplyShippedScriptAsync(
			"013_AddKeyEscrowWrappedDataKey.sql", _fixture.ConnectionString, CancellationToken.None);

		var keyId = $"wraponly-upgrade-{Guid.NewGuid():N}";
		var keyMaterial = RandomNumberGenerator.GetBytes(32);

		using var keyService = new WrapOnlyKeyService();
		using var service = Build(keyService);

		_ = await service.BackupKeyAsync(keyId, keyMaterial, null, CancellationToken.None);
		var tokens = await service.GenerateRecoveryTokensAsync(
			keyId, custodianCount: 3, threshold: 2, null, CancellationToken.None);

		var recovered = await service.RecoverKeyAsync(
			keyId, RecoveryToken.Combine(tokens.Take(2)), CancellationToken.None);

		recovered.ToArray().ShouldBe(keyMaterial,
			"after the migration an upgraded database must escrow and recover on a wrapping-only key "
			+ "service exactly as a fresh one does");
	}

	/// <summary>
	/// The migration is a no-op, not a failure, on a database that never provisioned key escrow.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The create script for these two tables is the one OPTIONAL script in this package's set: a consumer
	/// who never registers key escrow never runs it, so the tables legitimately do not exist. The migration
	/// must still apply cleanly, because the documented contract for the set is that every script is safe to
	/// run against a database holding only some of the tables.
	/// </para>
	/// <para>
	/// This arm is here because a column-only guard SILENTLY INVERTS on an absent table —
	/// <c>OBJECT_ID</c> returns null, a null object id matches no row in <c>sys.columns</c>, so "the column
	/// is missing" reads true and the <c>ALTER</c> runs against nothing. Measured: with the table guard
	/// removed, this arm fails with <c>Cannot find the object "compliance.KeyEscrow"</c>, and so does every
	/// other compliance suite whose database omits escrow.
	/// </para>
	/// <para>
	/// A database of its own, created on the same server, is what makes the absent case reachable: the
	/// shared one has the tables, so running this against it would assert nothing.
	/// </para>
	/// </remarks>
	[Fact]
	public async Task Apply_cleanly_to_a_database_that_never_provisioned_key_escrow()
	{
		_fixture.DockerAvailable.ShouldBeTrue(
			"migration safety on a database without escrow is a real-SqlServer invariant — never skipped.");

		var databaseName = $"EscrowMigrationNoOp_{Guid.NewGuid():N}";
		await _fixture.ExecuteScriptAsync($"CREATE DATABASE [{databaseName}];", CancellationToken.None);

		try
		{
			var target = new SqlConnectionStringBuilder(_fixture.ConnectionString)
			{
				InitialCatalog = databaseName,
			}.ConnectionString;

			// CONTROL — the escrow tables really are absent here, so the arm is exercising the absent case
			// rather than passing because the guards found the columns already present.
			await using (var probe = new SqlConnection(target))
			{
				await probe.OpenAsync(CancellationToken.None);
				var present = await probe.QuerySingleAsync<int>(
					@"SELECT COUNT(*) FROM sys.tables t JOIN sys.schemas s ON t.schema_id = s.schema_id
					  WHERE s.name = 'compliance' AND t.name IN ('KeyEscrow', 'KeyEscrowWrap')");

				present.ShouldBe(0, "the fresh database must not hold the escrow tables, or this arm is vacuous");
			}

			// The assertion IS that this does not throw.
			await ShippedKeyEscrowSchema.ApplyShippedScriptAsync(
				"013_AddKeyEscrowWrappedDataKey.sql", target, CancellationToken.None);
		}
		finally
		{
			await _fixture.ExecuteScriptAsync(
				$"ALTER DATABASE [{databaseName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{databaseName}];",
				CancellationToken.None);
		}
	}

	private SqlServerKeyEscrowService Build(IKeyManagementProvider keyService) =>
		new(
			// Deliberately only the connection string. Schema and table names are left at their defaults so
			// that the shipped script and the service have to agree without a test restating either.
			Microsoft.Extensions.Options.Options.Create(new SqlServerKeyEscrowOptions
			{
				ConnectionString = _fixture.ConnectionString,
			}),
			new AesGcmEncryptionProvider(keyService, NullLogger<AesGcmEncryptionProvider>.Instance),
			NullLogger<SqlServerKeyEscrowService>.Instance);

	private sealed class StoredWrap
	{
		public byte[]? Blob { get; init; }
		public string? WrappingKeyId { get; init; }
		public string? Algorithm { get; init; }
	}

	/// <summary>
	/// A key service that wraps and never exports, as a cloud KMS or an HSM does.
	/// </summary>
	private sealed class WrapOnlyKeyService : IKeyManagementProvider, IKeyWrappingProvider, IDisposable
	{
		private const string KeyId = "escrow-wrapping-key";
		private const int NonceBytes = 12;
		private const int TagBytes = 16;

		public Task<KeyMetadata?> GetKeyAsync(string keyId, CancellationToken cancellationToken) =>
			Task.FromResult<KeyMetadata?>(Metadata(keyId));

		public Task<KeyMetadata?> GetKeyVersionAsync(string keyId, int version, CancellationToken cancellationToken) =>
			Task.FromResult<KeyMetadata?>(Metadata(keyId));

		public Task<KeyMetadata?> GetActiveKeyAsync(string? purpose, CancellationToken cancellationToken) =>
			Task.FromResult<KeyMetadata?>(Metadata(KeyId));

		public Task<KeyRotationResult> RotateKeyAsync(
			string keyId,
			EncryptionAlgorithm algorithm,
			string? purpose,
			DateTimeOffset? expiresAt,
			CancellationToken cancellationToken) => throw new NotSupportedException();

		public Task<KeyMetadata> CreateKeyIfAbsentAsync(
			string keyId,
			EncryptionAlgorithm algorithm,
			string? purpose,
			CancellationToken cancellationToken) => Task.FromResult(Metadata(keyId));

		public Task<WrappedDataKey> WrapDataKeyAsync(
			string keyId,
			int version,
			byte[] dataKey,
			CancellationToken cancellationToken)
		{
			var nonce = new byte[NonceBytes];
			RandomNumberGenerator.Fill(nonce);

			var ciphertext = new byte[dataKey.Length];
			var tag = new byte[TagBytes];
			using (var aes = new AesGcm(ServiceHeldKey, TagBytes))
			{
				aes.Encrypt(nonce, dataKey, ciphertext, tag);
			}

			// nonce || tag || ciphertext -- opaque to the caller, which is the contract.
			var blob = new byte[NonceBytes + TagBytes + ciphertext.Length];
			nonce.CopyTo(blob, 0);
			tag.CopyTo(blob, NonceBytes);
			ciphertext.CopyTo(blob, NonceBytes + TagBytes);

			return Task.FromResult(new WrappedDataKey
			{
				CiphertextBlob = blob,
				WrappingKeyId = keyId,
				Algorithm = "test-aes-gcm"
			});
		}

		public Task<byte[]> UnwrapDataKeyAsync(
			string keyId,
			int version,
			WrappedDataKey wrappedKey,
			CancellationToken cancellationToken)
		{
			var blob = wrappedKey.CiphertextBlob;
			var nonce = blob.AsSpan(0, NonceBytes);
			var tag = blob.AsSpan(NonceBytes, TagBytes);
			var ciphertext = blob.AsSpan(NonceBytes + TagBytes);

			var dataKey = new byte[ciphertext.Length];
			using (var aes = new AesGcm(ServiceHeldKey, TagBytes))
			{
				aes.Decrypt(nonce, ciphertext, tag, dataKey);
			}

			return Task.FromResult(dataKey);
		}

		public void Dispose()
		{
		}

		private static KeyMetadata Metadata(string keyId) => new()
		{
			KeyId = keyId,
			Version = 1,
			Status = KeyStatus.Active,
			Algorithm = EncryptionAlgorithm.Aes256Gcm,
			CreatedAt = DateTimeOffset.UtcNow,
			IsFipsCompliant = true
		};
	}
}
