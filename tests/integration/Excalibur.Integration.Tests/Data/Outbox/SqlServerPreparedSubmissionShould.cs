// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0
using System.Text.Json;
using System.Text.Json.Serialization;
using Excalibur.Dispatch;
using Excalibur.Outbox;
using Excalibur.Outbox.SqlServer;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Tests.Shared.Helpers;

namespace Excalibur.Integration.Tests.Data.Outbox;

[Collection(SqlServerOutboxStoreTestCollection.CollectionName)]
[Trait("Category", "Integration")]
[Trait("Component", "Outbox")]
[Trait("Pattern", "Transaction")]
[Trait("Database", "SqlServer")]
public sealed class SqlServerPreparedSubmissionShould(SqlServerOutboxStoreContainerFixture fixture)
{
	private string? _connectionString;
	private SqlConnection CreateConnection() => new(_connectionString ?? fixture.ConnectionString);
	[Theory]
	[InlineData(false, false)]
	[InlineData(true, false)]
	[InlineData(false, true)]
	[InlineData(true, true)]
	public async Task ReconcileARealCommitAfterAClientSideCompletionFailure(bool injectFailure, bool injectCloseFailure)
	{
		await InitializeAsync();
		var injections = 0;
		var closeInjections = 0;
		SqlConnection? executionConnection = null;
		using var observer = new Inbox.CommerceOrderSubmissionShould.CommitDiagnostics(() =>
		{
			if (injectFailure) { injections++; throw new IOException("Injected after real SQL commit."); }
		}, () =>
		{
			if (injectCloseFailure) { closeInjections++; throw new IOException("Injected after real SQL connection close."); }
		});
		var arm = false;
		var store = CreateStore(() =>
		{
			var connection = CreateConnection();
			if (arm) { arm = false; executionConnection = connection; observer.Bind(connection); }
			return connection;
		});
		try
		{
			var message = Message();
			message.IsMultiTransport = true;
			message.TransportDeliveries.Add(new OutboundMessageTransport(message.Id, "one"));
			message.TransportDeliveries.Add(new OutboundMessageTransport(message.Id, "two"));
			var handle = await Prepare(store, message, DateTimeOffset.UtcNow.AddHours(1));
			arm = true; // Preparation already created and disposed its metadata-only connection.
			(await handle.StageAsync(CancellationToken.None)).ShouldBe(injectFailure ? OutboxStageResult.Unknown : OutboxStageResult.Staged);
			observer.AssertCompleted(failed: false);
			injections.ShouldBe(injectFailure ? 1 : 0);
			closeInjections.ShouldBe(injectCloseFailure ? 1 : 0);
			executionConnection.ShouldNotBeNull().State.ShouldBe(System.Data.ConnectionState.Closed);
			(await CountsAsync(message.Id)).ShouldBe((1, 1));
			(await TransportCountAsync(message.Id)).ShouldBe(2);
			(await handle.StageAsync(CancellationToken.None)).ShouldBe(OutboxStageResult.AlreadyStaged);
			(await CountsAsync(message.Id)).ShouldBe((1, 1));
			(await TransportCountAsync(message.Id)).ShouldBe(2);
			injections.ShouldBe(injectFailure ? 1 : 0);
			closeInjections.ShouldBe(injectCloseFailure ? 1 : 0);
		}
		finally
		{
			// CloseAfter injection interrupts object disposal after the actual connection has closed.
			// Disarm first, then finish object cleanup without another injected exception.
			observer.Dispose();
			if (executionConnection is not null) { await executionConnection.DisposeAsync(); }
		}
	}

    [Theory]
    [InlineData(true, false)]
    // No (changeTenant: true, appendSpace: true) case. A tenant that differs from another only by padding is
    // refused as the message is admitted -- OutboxMessage.FromOutboundMessage throws ArgumentException -- so it
    // can no longer reach a store to be compared against anything. That refusal is bound by
    // OutboxAdmissionRefusesAPaddedTenantShould in Excalibur.Outbox.Tests. Neither axis loses coverage here:
    // padding is still exercised by (false, true), which pads the message id, and the tenant is still varied by
    // (true, false), which changes its case.
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task NeverRecognizeADifferentExactIdentityAsAnExistingSubmission(bool changeTenant, bool appendSpace)
    {
        await InitializeAsync();
        var store = CreateStore();
        var message = Message();
        message.Id = "prepared-" + Guid.NewGuid().ToString("N");
        var originalId = message.Id;
        var originalTenant = message.TenantId;
        var expiry = DateTimeOffset.UtcNow.AddHours(1);
        var original = await Prepare(store, message, expiry);
        (await original.StageAsync(CancellationToken.None)).ShouldBe(OutboxStageResult.Staged);
        if (changeTenant)
        {
            message.TenantId = appendSpace ? message.TenantId + " " : message.TenantId!.ToUpperInvariant();
        }
        else
        {
            message.Id = appendSpace ? message.Id + " " : message.Id.ToUpperInvariant();
        }
        message.IsMultiTransport = true;
        message.TransportDeliveries.Add(new OutboundMessageTransport(message.Id, "candidate-only"));
        var other = await Prepare(store, message, expiry);
        // The existing delivery table has a global SQL-collated key. Collision is not a receipt
        // for this distinct ordinal tenant/message identity, even when SQL considers IDs equal.
        (await other.StageAsync(CancellationToken.None)).ShouldBe(OutboxStageResult.Unknown);
        (await original.StageAsync(CancellationToken.None)).ShouldBe(OutboxStageResult.AlreadyStaged);
        (await CountsAsync(originalId)).ShouldBe((1, 1));
        (await TransportCountAsync(message.Id)).ShouldBe(0);
        await using var connection = CreateConnection();
        await connection.OpenAsync();
        await using var command = new SqlCommand("""
            SELECT Id,TenantId,Payload FROM dbo.OutboxMessages WHERE Id=@id;
            SELECT CONVERT(int,COLLATIONPROPERTY(collation_name,'ComparisonStyle'))
            FROM sys.columns WHERE object_id=OBJECT_ID(N'dbo.OutboxMessages') AND name=N'Id';
            """, connection);
        command.Parameters.AddWithValue("@id", originalId);
        await using var reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).ShouldBeTrue();
        string.Equals(reader.GetString(0), originalId, StringComparison.Ordinal).ShouldBeTrue();
        string.Equals(reader.GetString(1), originalTenant, StringComparison.Ordinal).ShouldBeTrue();
        ((byte[])reader.GetValue(2)).ShouldBe(new byte[] { 1, 2, 3 });
        (await reader.NextResultAsync()).ShouldBeTrue();
        (await reader.ReadAsync()).ShouldBeTrue();
        (reader.GetInt32(0) & 1).ShouldBe(1, "This collision control requires actual case-insensitive SQL message-ID collation.");
    }

    [Fact]
    public async Task RefuseToInferSubmissionEvidenceFromALegacyDeliveryRow()
    {
        await InitializeAsync();
        var store = CreateStore();
        var message = Message();
        await store.StageMessageAsync(message, CancellationToken.None);
        var prepared = await Prepare(store, message, DateTimeOffset.UtcNow.AddHours(1));
        (await prepared.StageAsync(CancellationToken.None)).ShouldBe(OutboxStageResult.Unknown);
        (await CountsAsync(message.Id)).ShouldBe((1, 0));
    }

    [Fact]
    public async Task RollBackMessageTransportAndReceiptTogetherWhenALaterTransportFails()
    {
        await InitializeAsync();
        var store = CreateStore();
        var message = Message();
        message.IsMultiTransport = true;
        message.TransportDeliveries.Add(new OutboundMessageTransport(message.Id, "accepted"));
        message.TransportDeliveries.Add(new OutboundMessageTransport(message.Id, "reject"));
        var handle = await Prepare(store, message, DateTimeOffset.UtcNow.AddHours(1));
        await ExecuteSqlAsync("ALTER TABLE dbo.OutboxMessageTransports ADD CONSTRAINT CK_PreparedSubmission_Reject CHECK (TransportName <> 'reject');");
        try
        {
            (await Record.ExceptionAsync(() => handle.StageAsync(CancellationToken.None).AsTask())).ShouldNotBeNull();
            (await CountsAsync(message.Id)).ShouldBe((0, 0));
            (await TransportCountAsync(message.Id)).ShouldBe(0);
        }
        finally
        {
            await ExecuteSqlAsync("ALTER TABLE dbo.OutboxMessageTransports DROP CONSTRAINT CK_PreparedSubmission_Reject;");
        }
        (await handle.StageAsync(CancellationToken.None)).ShouldBe(OutboxStageResult.Staged);
        (await handle.StageAsync(CancellationToken.None)).ShouldBe(OutboxStageResult.AlreadyStaged);
        (await CountsAsync(message.Id)).ShouldBe((1, 1));
        (await TransportCountAsync(message.Id)).ShouldBe(2);
        await using var connection = CreateConnection();
        await connection.OpenAsync();
        await using var command = new SqlCommand("SELECT TransportName FROM dbo.OutboxMessageTransports WHERE MessageId=@id ORDER BY TransportName", connection);
        command.Parameters.AddWithValue("@id", message.Id);
        await using var reader = await command.ExecuteReaderAsync();
        var names = new List<string>();
        while (await reader.ReadAsync()) { names.Add(reader.GetString(0)); }
        names.ShouldBe(["accepted", "reject"]);
    }

	[Fact]
	public async Task RefuseAnIncompatibleConcurrentSubmission()
	{
		await InitializeAsync();
		var store = CreateStore();
		var message = Message();
		var expiry = DateTimeOffset.UtcNow.AddHours(1);
		var first = await Prepare(store, message, expiry);
		message.Payload = [4, 5, 6];
		var other = await Prepare(store, message, expiry);
		var results = await Task.WhenAll(first.StageAsync(CancellationToken.None).AsTask(), other.StageAsync(CancellationToken.None).AsTask());
		results.Count(r => r == OutboxStageResult.Staged).ShouldBe(1);
		results.Count(r => r == OutboxStageResult.Conflict).ShouldBe(1);
		(await CountsAsync(message.Id)).ShouldBe((1, 1));
	}

	[Fact]
	public async Task RetainExactSubmissionEvidenceAfterCallerMutationAndPayloadCleanup()
	{
		await InitializeAsync();
		var store = CreateStore();
		var message = Message();
		var header = new SubmissionHeader { Value = "original" };
		message.Headers["nested"] = header;
		var expiry = DateTimeOffset.UtcNow.AddHours(1).AddTicks(1234);
		var handle = await Prepare(store, message, expiry);
		var id = message.Id;
		message.Payload[0] = 99;
		header.Value = "mutated";
		message.Destination = "mutated";
		(await handle.StageAsync(CancellationToken.None)).ShouldBe(OutboxStageResult.Staged);
		(await handle.StageAsync(CancellationToken.None)).ShouldBe(OutboxStageResult.AlreadyStaged);
		await using (var connection = CreateConnection())
		{
			await connection.OpenAsync();
			await using var command = new SqlCommand("SELECT Payload,Headers,Destination FROM dbo.OutboxMessages WHERE Id=@id", connection);
			command.Parameters.AddWithValue("@id", id);
			await using var reader = await command.ExecuteReaderAsync();
			(await reader.ReadAsync()).ShouldBeTrue();
			((byte[])reader.GetValue(0)).ShouldBe(new byte[] { 1, 2, 3 });
			using var headers = JsonDocument.Parse(reader.GetString(1));
			headers.RootElement.GetProperty("nested").GetProperty("value").GetString().ShouldBe("original");
			reader.GetString(2).ShouldBe("destination");
		}
		await MarkSentAsync(id);
		(await store.CleanupAllTenantsSentMessagesAsync(DateTimeOffset.UtcNow, 100, CancellationToken.None)).ShouldBe(1);
		(await CountsAsync(id)).ShouldBe((0, 1));
		(await handle.StageAsync(CancellationToken.None)).ShouldBe(OutboxStageResult.AlreadyStaged);
		var changed = await Prepare(store, message, expiry);
		(await changed.StageAsync(CancellationToken.None)).ShouldBe(OutboxStageResult.Conflict);
		(await CountsAsync(id)).ShouldBe((0, 1));
	}

	[Fact]
	public async Task AtomicallyRecognizeConcurrentIdenticalSubmissions()
	{
		await InitializeAsync();
		var store = CreateStore();
		var message = Message();
		var expiry = DateTimeOffset.UtcNow.AddHours(1);
		var handles = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Prepare(store, message, expiry)));
		var results = await Task.WhenAll(handles.Select(h => h.StageAsync(CancellationToken.None).AsTask()));
		results.Count(r => r == OutboxStageResult.Staged).ShouldBe(1);
		results.Count(r => r == OutboxStageResult.AlreadyStaged).ShouldBe(7);
		(await CountsAsync(message.Id)).ShouldBe((1, 1));
	}

	[Fact]
	public async Task RefuseExpiredAdmissionWithoutInsertingRows()
	{
		await InitializeAsync();
		var message = Message();
		var handle = await Prepare(CreateStore(), message, DateTimeOffset.UnixEpoch);
		(await handle.StageAsync(CancellationToken.None)).ShouldBe(OutboxStageResult.AdmissionExpired);
		(await CountsAsync(message.Id)).ShouldBe((0, 0));
	}

	[Fact]
	public async Task RefuseAnOldHandleAfterItsReceiptAndPayloadExpire()
	{
		await InitializeAsync();
		var store = CreateStore();
		var message = Message();
		var expiry = DateTimeOffset.UtcNow.AddSeconds(10);
		var handle = await Prepare(store, message, expiry);
		(await handle.StageAsync(CancellationToken.None)).ShouldBe(OutboxStageResult.Staged);
		await MarkSentAsync(message.Id);
		await store.CleanupAllTenantsSentMessagesAsync(DateTimeOffset.UtcNow, 100, CancellationToken.None);
		(await CountsAsync(message.Id)).ShouldBe((0, 1));
		// This integration control waits on the same SQL clock that authorizes admission and cleanup.
		await using (var connection = CreateConnection())
		{
			await connection.OpenAsync();
			await using var wait = new SqlCommand("WHILE SYSUTCDATETIME() <= @expiry WAITFOR DELAY '00:00:00.050';", connection) { CommandTimeout = 20 };
			wait.Parameters.AddWithValue("@expiry", expiry);
			await wait.ExecuteNonQueryAsync();
		}
		await store.CleanupAllTenantsSentMessagesAsync(DateTimeOffset.UtcNow, 100, CancellationToken.None);
		(await CountsAsync(message.Id)).ShouldBe((0, 0));
		(await handle.StageAsync(CancellationToken.None)).ShouldBe(OutboxStageResult.AdmissionExpired);
		(await CountsAsync(message.Id)).ShouldBe((0, 0));
	}

	[Fact]
	public async Task KeepExpiryIrreversibleAfterReceiptCleanupAndAClockRollback()
	{
		await InitializeAsync();
		var store = CreateStore();
		var message = Message();
		var expiry = DateTimeOffset.UtcNow.AddHours(1);
		var handle = await Prepare(store, message, expiry);
		(await handle.StageAsync(CancellationToken.None)).ShouldBe(OutboxStageResult.Staged);
		await MarkSentAsync(message.Id);
		try
		{
			// Construct durable history from a server clock two hours ahead of its current value.
			// This tests rollback without changing the host or relying on wall-clock waits.
			await ExecuteSqlAsync("UPDATE dbo.OutboxSubmissions SET AdmissionExpiresAt=DATEADD(hour,2,SYSUTCDATETIME()) WHERE RecordKind=0;");
			(await handle.StageAsync(CancellationToken.None)).ShouldBe(OutboxStageResult.AlreadyStaged);
			await store.CleanupAllTenantsSentMessagesAsync(DateTimeOffset.UtcNow, 100, CancellationToken.None);
			(await CountsAsync(message.Id)).ShouldBe((0, 0));
			(await handle.StageAsync(CancellationToken.None)).ShouldBe(OutboxStageResult.AdmissionExpired);
			(await CountsAsync(message.Id)).ShouldBe((0, 0));
			(await FloorAsync()).ShouldBeGreaterThan(expiry);
		}
		finally
		{
			// Fixture-only reset: no live handles survive this test. Production must never reset history.
			await ExecuteSqlAsync("UPDATE dbo.OutboxSubmissions SET AdmissionExpiresAt=SYSUTCDATETIME() WHERE RecordKind=0;");
		}
	}

	[Fact]
	public async Task CommitASeparateExpiryFloorForConcurrentTerminalRefusals()
	{
		await InitializeAsync();
		await ExecuteSqlAsync("UPDATE dbo.OutboxSubmissions SET AdmissionExpiresAt='2000-01-01' WHERE RecordKind=0;");
		var store = CreateStore();
		var expiry = DateTimeOffset.UtcNow.AddMinutes(-1);
		var handles = new List<IPreparedOutboxStage>();
		for (var i = 0; i < 16; i++) { handles.Add(await Prepare(store, Message(), expiry)); }
		var results = await Task.WhenAll(handles.Select(handle => handle.StageAsync(CancellationToken.None).AsTask()));
		results.ShouldAllBe(result => result == OutboxStageResult.AdmissionExpired);
		(await FloorAsync()).ShouldBeGreaterThanOrEqualTo(expiry);
		foreach (var handle in handles) { (await CountsAsync(handle.MessageId)).ShouldBe((0, 0)); }
	}

	[Fact]
	public async Task ReportUnknownWhenExpiryCommitAcknowledgementFails()
	{
		await InitializeAsync();
		var injections = 0;
		using var observer = new Inbox.CommerceOrderSubmissionShould.CommitDiagnostics(() =>
		{
			injections++;
			throw new IOException("Injected after durable expiry commit.");
		});
		var arm = false;
		var store = CreateStore(() =>
		{
			var connection = CreateConnection();
			if (arm) { arm = false; observer.Bind(connection); }
			return connection;
		});
		var message = Message();
		var expiry = DateTimeOffset.UtcNow.AddMinutes(-1);
		var handle = await Prepare(store, message, expiry);
		arm = true;
		(await handle.StageAsync(CancellationToken.None)).ShouldBe(OutboxStageResult.Unknown);
		observer.AssertCompleted(failed: false);
		injections.ShouldBe(1);
		(await FloorAsync()).ShouldBeGreaterThanOrEqualTo(expiry);
		(await CountsAsync(message.Id)).ShouldBe((0, 0));
		(await handle.StageAsync(CancellationToken.None)).ShouldBe(OutboxStageResult.AdmissionExpired);
	}

	[Fact]
	public async Task RefuseAdmissionAndCleanupWhenDurableExpiryHistoryIsMissing()
	{
		await InitializeAsync();
		var store = CreateStore();
		var message = Message();
		var handle = await Prepare(store, message, DateTimeOffset.UtcNow.AddHours(1));
		// Preserve and restore the exact row, not a new current-time bootstrap.
		await ExecuteSqlAsync("SELECT * INTO dbo.PreparedClockBackup FROM dbo.OutboxSubmissions WHERE RecordKind=0; DELETE FROM dbo.OutboxSubmissions WHERE RecordKind=0;");
		try
		{
			await Should.ThrowAsync<InvalidOperationException>(() => handle.StageAsync(CancellationToken.None).AsTask());
			await Should.ThrowAsync<InvalidOperationException>(() => store.CleanupAllTenantsSentMessagesAsync(DateTimeOffset.UtcNow, 100, CancellationToken.None).AsTask());
			(await CountsAsync(message.Id)).ShouldBe((0, 0));
		}
		finally
		{
			await ExecuteSqlAsync("INSERT INTO dbo.OutboxSubmissions SELECT * FROM dbo.PreparedClockBackup; DROP TABLE dbo.PreparedClockBackup;");
		}
	}

	[Fact]
	public async Task RollBackExpiryAdvancementWhenCleanupFails()
	{
		await InitializeAsync();
		await ExecuteSqlAsync("UPDATE dbo.OutboxSubmissions SET AdmissionExpiresAt='2000-01-01' WHERE RecordKind=0;");
		var before = await FloorAsync();
		await ExecuteSqlAsync("CREATE TRIGGER dbo.PreparedCleanupFailure ON dbo.OutboxMessages AFTER DELETE AS THROW 51005, 'Injected cleanup failure', 1;");
		try
		{
			var error = await Should.ThrowAsync<Excalibur.Data.OperationFailedException>(() => CreateStore().CleanupAllTenantsSentMessagesAsync(DateTimeOffset.UtcNow, 100, CancellationToken.None).AsTask());
			error.InnerException.ShouldBeOfType<SqlException>().Number.ShouldBe(51005);
			(await FloorAsync()).ShouldBe(before);
		}
		finally { await ExecuteSqlAsync("DROP TRIGGER dbo.PreparedCleanupFailure;"); }
	}

	[Fact]
	public async Task ShareTheFloorForLiveAdmissionButBlockExpiryCommitUnderRcsi()
	{
		await InitializeAsync();
		await using var holder = CreateConnection();
		await holder.OpenAsync();
		await using var transaction = (SqlTransaction)await holder.BeginTransactionAsync();
		await using (var held = new SqlCommand("SELECT AdmissionExpiresAt FROM dbo.OutboxSubmissions WITH (HOLDLOCK) WHERE RecordKind=0 AND ReceiptKey=CONVERT(BINARY(32),0x00)", holder, transaction))
		{
			await held.ExecuteScalarAsync();
		}
		Task<OutboxStageResult>? expiryAttempt = null;
		try
		{
			var store = CreateStore();
			var live = await Prepare(store, Message(), DateTimeOffset.UtcNow.AddHours(1));
			(await live.StageAsync(CancellationToken.None).AsTask().WaitAsync(TimeSpan.FromSeconds(10)))
				.ShouldBe(OutboxStageResult.Staged); // No exclusive singleton lock on ordinary admission.
			var expired = await Prepare(store, Message(), DateTimeOffset.UtcNow.AddMinutes(-1));
			expiryAttempt = expired.StageAsync(CancellationToken.None).AsTask();
			await using var observer = CreateConnection();
			await observer.OpenAsync();
			await using var blocked = new SqlCommand("SELECT COUNT(*) FROM sys.dm_exec_requests WHERE blocking_session_id=@holder AND wait_type LIKE 'LCK_M_%'", observer);
			blocked.Parameters.AddWithValue("@holder", holder.ServerProcessId);
			using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
			while ((int)(await blocked.ExecuteScalarAsync(deadline.Token))! == 0)
			{
				expiryAttempt.IsCompleted.ShouldBeFalse("Expiry cannot acknowledge its floor while the retained shared lock prevents the update.");
				await Task.Delay(10, deadline.Token);
			}
			expiryAttempt.IsCompleted.ShouldBeFalse();
		}
		finally
		{
			await transaction.RollbackAsync();
			if (expiryAttempt is not null)
			{
				(await expiryAttempt.WaitAsync(TimeSpan.FromSeconds(10))).ShouldBe(OutboxStageResult.AdmissionExpired);
			}
		}
	}

	[Fact]
	public async Task KeepTheControlRowDistinctFromAnExpiredZeroKeyReceipt()
	{
		await InitializeAsync();
		await ExecuteSqlAsync("""
			UPDATE dbo.OutboxSubmissions SET AdmissionExpiresAt='2000-01-01' WHERE RecordKind=0;
			INSERT INTO dbo.OutboxSubmissions
			(RecordKind,ReceiptKey,OutboxTable,MessageId,TenantId,CanonicalVersion,SubmissionDigest,AdmissionExpiresAt)
			VALUES(1,CONVERT(BINARY(32),0x00),N'[dbo].[OutboxMessages]',N'zero-key',N'tenant',1,CONVERT(BINARY(32),0x00),'2000-01-01');
			""");
		(await CountsAsync("zero-key")).ShouldBe((0, 1));
		await CreateStore().CleanupAllTenantsSentMessagesAsync(DateTimeOffset.UtcNow, 100, CancellationToken.None);
		(await CountsAsync("zero-key")).ShouldBe((0, 0));
		(await FloorAsync()).ShouldBeGreaterThan(new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero));
		var live = await Prepare(CreateStore(), Message(), DateTimeOffset.UtcNow.AddHours(1));
		(await live.StageAsync(CancellationToken.None)).ShouldBe(OutboxStageResult.Staged);
	}

	private async Task<DateTimeOffset> FloorAsync()
	{
		await using var connection = CreateConnection();
		await connection.OpenAsync();
		await using var command = new SqlCommand("SELECT AdmissionExpiresAt FROM dbo.OutboxSubmissions WHERE RecordKind=0 AND ReceiptKey=CONVERT(BINARY(32),0x00)", connection);
		return (DateTimeOffset)(await command.ExecuteScalarAsync())!;
	}

	private async Task InitializeAsync()
	{
		fixture.DockerAvailable.ShouldBeTrue("Prepared submission verification requires real SQL.");
		await fixture.EnsureInitializedAsync();
		var database = "prepared_rcsi_" + Guid.NewGuid().ToString("N");
		await using (var admin = fixture.CreateConnection())
		{
			await admin.OpenAsync();
#pragma warning disable CA2100 // Database name is a fixed prefix plus a generated GUID, never external input.
			await using var create = new SqlCommand($"CREATE DATABASE [{database}]; ALTER DATABASE [{database}] SET READ_COMMITTED_SNAPSHOT ON;", admin);
#pragma warning restore CA2100
			await create.ExecuteNonQueryAsync();
		}
		_connectionString = new SqlConnectionStringBuilder(fixture.ConnectionString) { InitialCatalog = database }.ConnectionString;
		await using var connection = CreateConnection();
		await connection.OpenAsync();
		foreach (var sql in ShippedSchemaScript.ReadSqlCmdBatches("src/Excalibur/Excalibur.Outbox.SqlServer/Scripts/001_CreateOutboxSchema.sql"))
		{
#pragma warning disable CA2100 // Execute the repository's shipped DDL unchanged.
			await using var schema = new SqlCommand(sql, connection);
#pragma warning restore CA2100
			await schema.ExecuteNonQueryAsync();
		}
		await using var verify = new SqlCommand("SELECT is_read_committed_snapshot_on FROM sys.databases WHERE database_id=DB_ID()", connection);
		((bool)(await verify.ExecuteScalarAsync())!).ShouldBeTrue();
	}

	private SqlServerOutboxStore CreateStore(Func<SqlConnection>? factory = null) => new(factory ?? CreateConnection,
		new SqlServerOutboxOptions { ConnectionString = _connectionString! }, payloadSerializer: null,
		inboxOptions: null, logger: NullLogger<SqlServerOutboxStore>.Instance,
		metadataSerialization: new OutboxMetadataSerialization(options => new SubmissionJson(options)));

	private static Task<IPreparedOutboxStage> Prepare(IOutboxStore store, OutboundMessage message, DateTimeOffset expiry) =>
		((IOutboxPreparer)store.GetService(typeof(IOutboxPreparer))!).PrepareMessageAsync(message, expiry, CancellationToken.None).AsTask();

	private static OutboundMessage Message() => new("type", [1, 2, 3], "destination") { TenantId = "submission-tenant" };

	private async Task ExecuteSqlAsync(string sql)
	{
		await using var connection = CreateConnection();
		await connection.OpenAsync();
#pragma warning disable CA2100 // Only fixed test DDL statements call this helper.
		await using var command = new SqlCommand(sql, connection);
#pragma warning restore CA2100
		await command.ExecuteNonQueryAsync();
	}

	private async Task<int> TransportCountAsync(string id)
	{
		await using var connection = CreateConnection();
		await connection.OpenAsync();
		await using var command = new SqlCommand("SELECT COUNT(*) FROM dbo.OutboxMessageTransports WHERE MessageId=@id", connection);
		command.Parameters.AddWithValue("@id", id);
		return (int)(await command.ExecuteScalarAsync())!;
	}

	private async Task MarkSentAsync(string id)
	{
		await using var connection = CreateConnection();
		await connection.OpenAsync();
		await using var command = new SqlCommand("UPDATE dbo.OutboxMessages SET Status=2, SentAt=DATEADD(day,-1,SYSUTCDATETIME()), RetryCount=5 WHERE Id=@id", connection);
		command.Parameters.AddWithValue("@id", id);
		await command.ExecuteNonQueryAsync();
	}

	private async Task<(int Messages, int Receipts)> CountsAsync(string id)
	{
		await using var connection = CreateConnection();
		await connection.OpenAsync();
		await using var command = new SqlCommand("SELECT (SELECT COUNT(*) FROM dbo.OutboxMessages WHERE Id=@id),(SELECT COUNT(*) FROM dbo.OutboxSubmissions WHERE RecordKind=1 AND MessageId=@id)", connection);
		command.Parameters.AddWithValue("@id", id);
		await using var reader = await command.ExecuteReaderAsync();
		(await reader.ReadAsync()).ShouldBeTrue();
		return (reader.GetInt32(0), reader.GetInt32(1));
	}
}

internal sealed class SubmissionHeader
{
	public string Value { get; set; } = string.Empty;
}

[JsonSerializable(typeof(Dictionary<string, object>))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(SubmissionHeader))]
internal sealed partial class SubmissionJson : JsonSerializerContext;
