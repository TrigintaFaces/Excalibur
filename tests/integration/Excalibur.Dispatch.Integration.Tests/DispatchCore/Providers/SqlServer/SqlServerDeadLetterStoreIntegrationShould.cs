// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Data.SqlServer;
using Excalibur.Dispatch;
using Excalibur.Dispatch.Integration.Tests.Compliance.SqlServer;
using Excalibur.Dispatch.Integration.Tests.DispatchCore.DeadLetter;
using System.Diagnostics.CodeAnalysis;

using Dapper;

using Excalibur.Data.SqlServer.ErrorHandling;
using Excalibur.Dispatch.ErrorHandling;

using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;

using Shouldly;

using Tests.Shared;
using Tests.Shared.Categories;
using Tests.Shared.Fixtures;

namespace Excalibur.Dispatch.Integration.Tests.DispatchCore.Providers.SqlServer;

/// <summary>
/// Integration tests for <see cref="SqlServerDeadLetterStore"/> using TestContainers.
/// Tests real SQL Server database operations for dead letter queue persistence.
/// </summary>
[IntegrationTest]
[Collection(ContainerCollections.SqlServer)]
[Trait(TraitNames.Component, TestComponents.Data)]
[Trait("Database", "SqlServer")]
[Trait("Pattern", "STORE")]
[SuppressMessage("Design", "CA1506", Justification = "Integration test requires multiple dependencies for proper setup")]
[Trait(TraitNames.Category, TestCategories.Integration)]
[Trait(TraitNames.Component, TestComponents.Core)]
public sealed class SqlServerDeadLetterStoreIntegrationShould : IntegrationTestBase
{
	private readonly SqlServerFixture _sqlFixture;

	/// <summary>
	/// Initializes a new instance of the <see cref="SqlServerDeadLetterStoreIntegrationShould"/> class.
	/// </summary>
	/// <param name="sqlFixture">The SQL Server container fixture.</param>
	public SqlServerDeadLetterStoreIntegrationShould(SqlServerFixture sqlFixture)
	{
		_sqlFixture = sqlFixture;
	}

	/// <summary>
	/// Tests that a dead letter message can be stored and retrieved by ID.
	/// </summary>
	[Fact]
	[SuppressMessage("Trimming", "IL2026", Justification = "Test code")]
	[SuppressMessage("AOT", "IL3050", Justification = "Test code")]
	public async Task StoreAndRetrieveDeadLetterMessage()
	{
		// Arrange
		await InitializeDeadLetterTableAsync();
		var store = CreateDeadLetterStore();
		var message = CreateTestDeadLetterMessage();

		// Act
		await store.StoreAsync(message, TestCancellationToken);
		var loaded = await store.GetByIdAsync(message.MessageId, TestCancellationToken);

		// Assert
		_ = loaded.ShouldNotBeNull();
		loaded.MessageId.ShouldBe(message.MessageId);
		loaded.MessageType.ShouldBe(message.MessageType);
		loaded.MessageBody.ShouldBe(message.MessageBody);
		loaded.Reason.ShouldBe(message.Reason);
		loaded.ProcessingAttempts.ShouldBe(message.ProcessingAttempts);
	}

	/// <summary>
	/// Tests that retrieving a non-existent message returns null.
	/// </summary>
	[Fact]
	[SuppressMessage("AOT", "IL3050", Justification = "Test code")]
	public async Task ReturnNullForNonExistentMessage()
	{
		// Arrange
		await InitializeDeadLetterTableAsync();
		var store = CreateDeadLetterStore();

		// Act
		var loaded = await store.GetByIdAsync("non-existent-id", TestCancellationToken);

		// Assert
		loaded.ShouldBeNull();
	}

	/// <summary>
	/// Tests that dead letter messages can be filtered by message type.
	/// </summary>
	[Fact]
	[SuppressMessage("Trimming", "IL2026", Justification = "Test code")]
	[SuppressMessage("AOT", "IL3050", Justification = "Test code")]
	public async Task FilterMessagesByType()
	{
		// Arrange
		await InitializeDeadLetterTableAsync();
		await ClearAllMessagesAsync();
		var store = CreateDeadLetterStore();

		var message1 = CreateTestDeadLetterMessage(messageType: "OrderCreated");
		var message2 = CreateTestDeadLetterMessage(messageType: "OrderCreated");
		var message3 = CreateTestDeadLetterMessage(messageType: "PaymentFailed");

		await store.StoreAsync(message1, TestCancellationToken);
		await store.StoreAsync(message2, TestCancellationToken);
		await store.StoreAsync(message3, TestCancellationToken);

		// Act
		var filter = new DeadLetterFilter { MessageType = "OrderCreated" };
		var results = (await store.GetMessagesAsync(filter, TestCancellationToken)).ToList();

		// Assert
		results.Count.ShouldBe(2);
		results.ShouldAllBe(m => m.MessageType == "OrderCreated");
	}

	/// <summary>
	/// Tests that the count of dead letter messages is correct.
	/// </summary>
	[Fact]
	[SuppressMessage("Trimming", "IL2026", Justification = "Test code")]
	[SuppressMessage("AOT", "IL3050", Justification = "Test code")]
	public async Task CountDeadLetterMessages()
	{
		// Arrange
		await InitializeDeadLetterTableAsync();
		await ClearAllMessagesAsync();
		var store = CreateDeadLetterStore();

		await store.StoreAsync(CreateTestDeadLetterMessage(), TestCancellationToken);
		await store.StoreAsync(CreateTestDeadLetterMessage(), TestCancellationToken);
		await store.StoreAsync(CreateTestDeadLetterMessage(), TestCancellationToken);

		// Act
		var count = await store.GetCountAsync(TestCancellationToken);

		// Assert
		count.ShouldBe(3);
	}

	/// <summary>
	/// Tests that a dead letter message can be deleted.
	/// </summary>
	[Fact]
	[SuppressMessage("Trimming", "IL2026", Justification = "Test code")]
	[SuppressMessage("AOT", "IL3050", Justification = "Test code")]
	public async Task DeleteDeadLetterMessage()
	{
		// Arrange
		await InitializeDeadLetterTableAsync();
		var store = CreateDeadLetterStore();
		var message = CreateTestDeadLetterMessage();

		await store.StoreAsync(message, TestCancellationToken);

		// Act
		var deleted = await store.DeleteAsync(message.MessageId, TestCancellationToken);
		var loaded = await store.GetByIdAsync(message.MessageId, TestCancellationToken);

		// Assert
		deleted.ShouldBeTrue();
		loaded.ShouldBeNull();
	}

	/// <summary>
	/// Tests that deleting a non-existent message returns false.
	/// </summary>
	[Fact]
	public async Task ReturnFalseWhenDeletingNonExistentMessage()
	{
		// Arrange
		await InitializeDeadLetterTableAsync();
		var store = CreateDeadLetterStore();

		// Act
		var deleted = await store.DeleteAsync("non-existent-id", TestCancellationToken);

		// Assert
		deleted.ShouldBeFalse();
	}

	/// <summary>
	/// Tests that a message can be marked as replayed.
	/// </summary>
	[Fact]
	[SuppressMessage("Trimming", "IL2026", Justification = "Test code")]
	[SuppressMessage("AOT", "IL3050", Justification = "Test code")]
	public async Task MarkMessageAsReplayed()
	{
		// Arrange
		await InitializeDeadLetterTableAsync();
		var store = CreateDeadLetterStore();
		var message = CreateTestDeadLetterMessage();

		await store.StoreAsync(message, TestCancellationToken);

		// Act
		await store.MarkAsReplayedAsync(message.MessageId, TestCancellationToken);
		var loaded = await store.GetByIdAsync(message.MessageId, TestCancellationToken);

		// Assert
		_ = loaded.ShouldNotBeNull();
		loaded.IsReplayed.ShouldBeTrue();
		loaded.ReplayedAt.ShouldNotBeNull();
	}

	/// <summary>
	/// Tests that old messages are cleaned up based on retention days.
	/// </summary>
	[Fact]
	[SuppressMessage("Trimming", "IL2026", Justification = "Test code")]
	[SuppressMessage("AOT", "IL3050", Justification = "Test code")]
	public async Task CleanupOldMessages()
	{
		// Arrange
		await InitializeDeadLetterTableAsync();
		await ClearAllMessagesAsync();
		var store = CreateDeadLetterStore();

		// Store a message with old timestamp
		var oldMessage = CreateTestDeadLetterMessage();
		oldMessage.MovedToDeadLetterAt = DateTimeOffset.UtcNow.AddDays(-31);
		await store.StoreAsync(oldMessage, TestCancellationToken);

		// Store a recent message
		var recentMessage = CreateTestDeadLetterMessage();
		await store.StoreAsync(recentMessage, TestCancellationToken);

		// Act - cleanup messages older than 30 days
		var cleanedUp = await store.CleanupOldMessagesAsync(30, TestCancellationToken);

		// Assert
		cleanedUp.ShouldBe(1);
		var remaining = await store.GetCountAsync(TestCancellationToken);
		remaining.ShouldBe(1);
	}

	/// <summary>
	/// Tests that messages can be filtered by source system.
	/// </summary>
	[Fact]
	[SuppressMessage("Trimming", "IL2026", Justification = "Test code")]
	[SuppressMessage("AOT", "IL3050", Justification = "Test code")]
	public async Task FilterMessagesBySourceSystem()
	{
		// Arrange
		await InitializeDeadLetterTableAsync();
		await ClearAllMessagesAsync();
		var store = CreateDeadLetterStore();

		var message1 = CreateTestDeadLetterMessage(sourceSystem: "OrderService");
		var message2 = CreateTestDeadLetterMessage(sourceSystem: "OrderService");
		var message3 = CreateTestDeadLetterMessage(sourceSystem: "PaymentService");

		await store.StoreAsync(message1, TestCancellationToken);
		await store.StoreAsync(message2, TestCancellationToken);
		await store.StoreAsync(message3, TestCancellationToken);

		// Act
		var filter = new DeadLetterFilter { SourceSystem = "OrderService" };
		var results = (await store.GetMessagesAsync(filter, TestCancellationToken)).ToList();

		// Assert
		results.Count.ShouldBe(2);
		results.ShouldAllBe(m => m.SourceSystem == "OrderService");
	}

	/// <summary>
	/// Tests that custom properties are preserved through round-trip.
	/// </summary>
	[Fact]
	[SuppressMessage("Trimming", "IL2026", Justification = "Test code")]
	[SuppressMessage("AOT", "IL3050", Justification = "Test code")]
	public async Task PreserveCustomProperties()
	{
		// Arrange
		await InitializeDeadLetterTableAsync();
		var store = CreateDeadLetterStore();
		var message = CreateTestDeadLetterMessage();
		message.Properties["CustomKey"] = "CustomValue";
		message.Properties["AnotherKey"] = "AnotherValue";

		// Act
		await store.StoreAsync(message, TestCancellationToken);
		var loaded = await store.GetByIdAsync(message.MessageId, TestCancellationToken);

		// Assert
		_ = loaded.ShouldNotBeNull();
		loaded.Properties.Count.ShouldBe(2);
		loaded.Properties["CustomKey"].ShouldBe("CustomValue");
		loaded.Properties["AnotherKey"].ShouldBe("AnotherValue");
	}

    [Theory]
    [InlineData("tenant", "tenant ")]
    [InlineData("tenant ", "tenant")]
    [InlineData(null, "__untenanted__ ")]
    [InlineData("__untenanted__ ", null)]
    public async Task ConfineEveryOperationToExactTenant(string? firstTenant, string? secondTenant)
    {
        await InitializeDeadLetterTableAsync();
        await ClearAllMessagesAsync();
        var ct = TestCancellationToken;

        // Exactly one side of each row is padded. A padded identifier is refused at every door that
        // authors a tenant identity, so that side cannot be a caller: its row is stored under a staging
        // tenant and re-stamped with the raw client, and every operation is made as the unpadded tenant.
        var (plainTenant, paddedTenant) = RawTenantRows.IsPadded(firstTenant) ? (secondTenant, firstTenant!) : (firstTenant, secondTenant!);
        RawTenantRows.IsPadded(paddedTenant).ShouldBeTrue();
        RawTenantRows.IsPadded(plainTenant).ShouldBeFalse();
        await Should.ThrowAsync<ArgumentException>(() => CreateDeadLetterStore(paddedTenant).GetCountAsync(ct));

        const string table = "[dbo].[DeadLetterMessages]";
        var plain = CreateDeadLetterStore(plainTenant);
        var stagingTenant = RawTenantRows.NewStagingTenant();
        var original = CreateTestDeadLetterMessage();
        original.MessageBody = "padded-tenant-body";
        original.MovedToDeadLetterAt = DateTimeOffset.UtcNow.AddDays(-60);
        await CreateDeadLetterStore(stagingTenant).StoreAsync(original, ct);
        (await RawTenantRows.RestampAsync(_sqlFixture.ConnectionString, table, stagingTenant, paddedTenant, ct)).ShouldBe(1);

        Task<int> PaddedRowsAsync(bool replayed) => RawTenantRows.CountExactAsync(
            _sqlFixture.ConnectionString, table, paddedTenant,
            "MessageId = @MessageId AND MessageBody = 'padded-tenant-body' AND IsReplayed = @IsReplayed",
            new { original.MessageId, IsReplayed = replayed }, ct);
        async Task SetPaddedReplayedAsync(bool replayed)
        {
            await using var connection = new SqlConnection(_sqlFixture.ConnectionString);
            await connection.OpenAsync(ct);
            (await connection.ExecuteAsync(
                $"UPDATE {table} SET IsReplayed = @IsReplayed WHERE MessageId = @MessageId AND DATALENGTH(TenantId) = DATALENGTH(@TenantId)",
                new { original.MessageId, IsReplayed = replayed, TenantId = paddedTenant })).ShouldBe(1);
        }

        // A foreign-only row must not count as present, even in the replay verdict's second query.
        (await plain.GetByIdAsync(original.MessageId, ct)).ShouldBeNull();
        (await plain.GetMessagesAsync(new DeadLetterFilter(), ct)).ShouldBeEmpty();
        (await plain.GetCountAsync(ct)).ShouldBe(0);
        (await plain.MarkAsReplayedAsync(original.MessageId, ct)).ShouldBe(DeadLetterReplayOutcome.MessageNotFound);
        (await PaddedRowsAsync(replayed: false)).ShouldBe(1);
        await SetPaddedReplayedAsync(true);
        await plain.ReleaseReplayClaimAsync(original.MessageId, ct);
        (await PaddedRowsAsync(replayed: true)).ShouldBe(1, "the neighbour must not release the padded tenant's replay claim.");
        await SetPaddedReplayedAsync(false);
        (await plain.DeleteAsync(original.MessageId, ct)).ShouldBeFalse();
        (await plain.CleanupOldMessagesAsync(30, ct)).ShouldBe(0);
        (await PaddedRowsAsync(replayed: false)).ShouldBe(1);

        // The same producer message ID is valid in both exact tenant partitions.
        var neighbor = CreateTestDeadLetterMessage();
        neighbor.MessageId = original.MessageId;
        neighbor.MessageBody = "plain-tenant-body";
        neighbor.MovedToDeadLetterAt = original.MovedToDeadLetterAt;
        await plain.StoreAsync(neighbor, ct);
        (await plain.GetByIdAsync(original.MessageId, ct)).ShouldNotBeNull().MessageBody.ShouldBe(neighbor.MessageBody);
        (await plain.GetMessagesAsync(new DeadLetterFilter(), ct)).ShouldHaveSingleItem().Id.ShouldBe(neighbor.Id);
        (await plain.GetCountAsync(ct)).ShouldBe(1);
        (await plain.MarkAsReplayedAsync(original.MessageId, ct)).ShouldBe(DeadLetterReplayOutcome.Claimed);
        (await PaddedRowsAsync(replayed: false)).ShouldBe(1, "claiming the neighbour's row must not claim the padded tenant's.");
        (await plain.MarkAsReplayedAsync(original.MessageId, ct)).ShouldBe(DeadLetterReplayOutcome.AlreadyReplayed);
        await plain.ReleaseReplayClaimAsync(original.MessageId, ct);
        (await plain.GetByIdAsync(original.MessageId, ct)).ShouldNotBeNull().IsReplayed.ShouldBeFalse();
        (await plain.DeleteAsync(original.MessageId, ct)).ShouldBeTrue();
        (await PaddedRowsAsync(replayed: false)).ShouldBe(1);
        await plain.StoreAsync(neighbor, ct);
        (await plain.CleanupOldMessagesAsync(30, ct)).ShouldBe(1);
        (await PaddedRowsAsync(replayed: false)).ShouldBe(1, "the neighbour's retention sweep must not delete the padded tenant's row.");
    }

	private SqlServerDeadLetterStore CreateDeadLetterStore(string? tenantId = null)
	{
		var options = Microsoft.Extensions.Options.Options.Create(new SqlServerDeadLetterOptions
		{
			ConnectionString = _sqlFixture.ConnectionString,
			SchemaName = "dbo",
			TableName = "DeadLetterMessages",
		});
		var logger = NullLogger<SqlServerDeadLetterStore>.Instance;

		// No ambient tenant: these arms exercise the single-tenant host shape, which is the configuration a
		// consumer gets when they never register an ITenantContext. The store folds a null context onto the
		// untenanted partition rather than emitting a tenant-blind statement, so this stays a concrete term.
		return new SqlServerDeadLetterStore(options, tenantContext: new TestTenantContext(tenantId ?? TenantScope.UntenantedSentinel), new SqlDataAccessPolicyFactory(NullLogger<SqlDataAccessPolicyFactory>.Instance), logger);
	}

	private static DeadLetterMessage CreateTestDeadLetterMessage(
		string? messageType = null,
		string? sourceSystem = null)
	{
		return new DeadLetterMessage
		{
			MessageId = Guid.NewGuid().ToString("N"),
			MessageType = messageType ?? "TestMessageType",
			MessageBody = """{"key":"value"}""",
			MessageMetadata = """{"correlationId":"test-123"}""",
			Reason = "Processing failed after max retries",
			ExceptionDetails = "System.InvalidOperationException: Test failure",
			ProcessingAttempts = 3,
			MovedToDeadLetterAt = DateTimeOffset.UtcNow,
			FirstAttemptAt = DateTimeOffset.UtcNow.AddMinutes(-5),
			LastAttemptAt = DateTimeOffset.UtcNow.AddSeconds(-10),
			SourceSystem = sourceSystem ?? "TestService",
			CorrelationId = Guid.NewGuid().ToString("N"),
		};
	}

	private async Task ClearAllMessagesAsync()
	{
		await using var connection = new SqlConnection(_sqlFixture.ConnectionString);
		await connection.OpenAsync(TestCancellationToken);
		_ = await connection.ExecuteAsync("DELETE FROM [dbo].[DeadLetterMessages]");
	}

	private Task InitializeDeadLetterTableAsync() =>
        ShippedDeadLetterSchema.ProvisionSqlServerAsync(_sqlFixture.ConnectionString, TestCancellationToken);
}
