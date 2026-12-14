// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Data;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;

using Excalibur.Dispatch;
using Excalibur.Inbox.SqlServer;

using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Excalibur.Integration.Tests.Data.Inbox;

[Collection(SqlServerInboxStoreTestCollection.CollectionName)]
[Trait("Category", "Integration")]
[Trait("Component", "Inbox")]
[Trait("Pattern", "Regression")]
[Trait("Database", "SqlServer")]
public sealed class SqlServerInboxRecoveryNoCountShould(SqlServerInboxStoreContainerFixture fixture)
{
	[Theory]
	[InlineData(false, false, false)]
	[InlineData(false, false, true)]
	[InlineData(false, true, false)]
	[InlineData(false, true, true)]
	[InlineData(true, false, false)]
	[InlineData(true, false, true)]
	[InlineData(true, true, false)]
	[InlineData(true, true, true)]
	public async Task ReturnTheAtomicDispositionOutcomeRegardlessOfSessionRowCounts(
		bool noCount, bool leased, bool recordFailure)
	{
		fixture.DockerAvailable.ShouldBeTrue("This regression requires the real SQL Server provider. " + fixture.InitializationError);
		await fixture.EnsureInitializedAsync().ConfigureAwait(false);
		var store = new SqlServerInboxStore(() => ConfiguredConnection(noCount),
			new SqlServerInboxOptions { ConnectionString = fixture.ConnectionString, TableName = fixture.TableName },
			NullLogger<SqlServerInboxStore>.Instance, new FixedTenantContext(),
			Options.Create(new TenantContextOptions { RequireTenant = true }));
		var messageId = Guid.NewGuid().ToString("N");
		const string handler = "recovery-no-count";
		var partition = KeyedTenantPartition.FromStoredValue(FixedTenantContext.Id);
		var ct = CancellationToken.None;
		_ = await store.CreateEntryAsync(messageId, handler, "message", [1, 2, 255],
			new Dictionary<string, object> { ["seed"] = "kept" }, ct).ConfigureAwait(false);
		(await store.MarkFailedAsync(partition, messageId, handler, "initial", 2, ct).ConfigureAwait(false))
			.ShouldBe(InboxMarkFailedOutcome.Applied);

		await using (var connection = fixture.CreateConnection())
		{
			await connection.OpenAsync(ct).ConfigureAwait(false);
			await using var command = new SqlCommand("""
				UPDATE dbo.inbox_messages SET LastAttemptAt = NULL
				WHERE MessageId = @MessageId AND HandlerType = @HandlerType AND TenantId = @TenantId
				""", connection);
			_ = command.Parameters.AddWithValue("@MessageId", messageId);
			_ = command.Parameters.AddWithValue("@HandlerType", handler);
			_ = command.Parameters.AddWithValue("@TenantId", FixedTenantContext.Id);
			_ = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
		}

		(await store.GetAllTenantsRecoveryEntriesAsync(DateTimeOffset.UtcNow, 1000, ct).ConfigureAwait(false))
			.ShouldContain(entry => entry.MessageId == messageId);
		InboxRetryLease? receipt = leased
			? (await store.TryAcquireRecoveryLeaseAsync(messageId, handler, TimeSpan.FromMinutes(1),
				DateTimeOffset.UtcNow, ct).ConfigureAwait(false)).ShouldNotBeNull()
			: null;
		var before = (await store.GetEntryAsync(messageId, handler, ct).ConfigureAwait(false)).ShouldNotBeNull();

		async ValueTask<bool> RecordAsync(int count) => receipt.HasValue
			? await store.RecordRecoveryDispositionAsync(messageId, handler,
				new InboxRetryLease(receipt.Value.Token, count), InboxRecoveryDisposition.DeadLetterAcknowledged,
				recordFailure, "acknowledged", ct).ConfigureAwait(false)
			: await store.RecordRecoveryDispositionAsync(partition, messageId, handler, count,
				InboxRecoveryDisposition.DeadLetterAcknowledged, recordFailure, "acknowledged", ct).ConfigureAwait(false);

		(await RecordAsync(3).ConfigureAwait(false)).ShouldBeFalse("a mismatched count must not mutate the entry");
		var refused = (await store.GetEntryAsync(messageId, handler, ct).ConfigureAwait(false)).ShouldNotBeNull();
		refused.Status.ShouldBe(before.Status);
		refused.RecoveryDisposition.ShouldBe(InboxRecoveryDisposition.None);
		refused.RetryCount.ShouldBe(before.RetryCount);
		refused.LastAttemptAt.ShouldBe(before.LastAttemptAt);
		refused.LastError.ShouldBe(before.LastError);

		(await RecordAsync(2).ConfigureAwait(false)).ShouldBeTrue("NOCOUNT must not turn a committed acknowledgement into false");
		var recorded = (await store.GetEntryAsync(messageId, handler, ct).ConfigureAwait(false)).ShouldNotBeNull();
		recorded.Status.ShouldBe(InboxStatus.Failed);
		recorded.RecoveryDisposition.ShouldBe(InboxRecoveryDisposition.DeadLetterAcknowledged);
		recorded.RetryCount.ShouldBe(recordFailure ? 3 : 2);
		recorded.LastError.ShouldBe("acknowledged");
		recorded.Payload.ShouldBe(new byte[] { 1, 2, 255 });
		recorded.Metadata["seed"].ShouldBeOfType<System.Text.Json.JsonElement>().GetString().ShouldBe("kept");
		if (recordFailure)
		{
			recorded.LastAttemptAt.ShouldNotBeNull();
		}
		else
		{
			recorded.LastAttemptAt.ShouldBe(before.LastAttemptAt);
		}

		(await RecordAsync(2).ConfigureAwait(false)).ShouldBeFalse("an acknowledged outcome cannot be recorded twice");
		var replay = (await store.GetEntryAsync(messageId, handler, ct).ConfigureAwait(false)).ShouldNotBeNull();
		replay.RecoveryDisposition.ShouldBe(recorded.RecoveryDisposition);
		replay.RetryCount.ShouldBe(recorded.RetryCount);
		replay.LastAttemptAt.ShouldBe(recorded.LastAttemptAt);
	}

	[SuppressMessage("Performance", "CA1849:Call async methods when in an async method",
		Justification = "StateChange is synchronous; verify the test session option before OpenAsync returns without async-void or changing global server options.")]
	private SqlConnection ConfiguredConnection(bool noCount)
	{
		var connection = fixture.CreateConnection();
		connection.StateChange += (_, change) =>
		{
			if (change.CurrentState != ConnectionState.Open)
			{
				return;
			}

			using var setup = connection.CreateCommand();
			setup.CommandText = "SET NOCOUNT OFF; SELECT @@OPTIONS & 512";
			if (noCount)
			{
				setup.CommandText = "SET NOCOUNT ON; SELECT @@OPTIONS & 512";
			}

			Convert.ToInt32(setup.ExecuteScalar(), CultureInfo.InvariantCulture).ShouldBe(noCount ? 512 : 0);
		};
		return connection;
	}

	private sealed class FixedTenantContext : ITenantContext
	{
		internal const string Id = "recovery-no-count";
		public string TenantId => Id;
		public bool HasTenant => true;
	}
}
