// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Dapper;

using Excalibur.Dispatch;
using Excalibur.Inbox.SqlServer;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using Shouldly;

using Scenario = Excalibur.Integration.Tests.Data.Inbox.InboxFinalizationUnderCallerCancellation;
using ValidationException = Excalibur.Dispatch.Exceptions.ValidationException;

#pragma warning disable CA2100 // SQL strings are safe - schema/table names are constants in test fixture

namespace Excalibur.Integration.Tests.Data.Inbox;

/// <summary>
/// Inbox finalization under caller cancellation, and what a refused message leaves, on a real SQL Server.
/// See <see cref="InboxFinalizationUnderCallerCancellation"/>. Never skipped: no container is a failure.
/// </summary>
[Collection(SqlServerInboxStoreTestCollection.CollectionName)]
[Trait("Category", "Integration")]
[Trait("Component", "Inbox")]
[Trait("Database", "SqlServer")]
public sealed class SqlServerInboxFinalizationUnderCallerCancellationShould : IAsyncLifetime, IInboxRowProbe
{
	private readonly SqlServerInboxStoreContainerFixture _fixture;
	private SqlServerInboxStore _store = null!;

	public SqlServerInboxFinalizationUnderCallerCancellationShould(SqlServerInboxStoreContainerFixture fixture) => _fixture = fixture;

	private string Table => $"[{_fixture.SchemaName}].[{_fixture.TableName}]";

	public async ValueTask InitializeAsync()
	{
		_fixture.DockerAvailable.ShouldBeTrue("SQL Server container must be available - this arm is never skipped.");
		await _fixture.EnsureInitializedAsync().ConfigureAwait(false);
		await _fixture.CleanupTableAsync().ConfigureAwait(false);

		_store = new SqlServerInboxStore(
			Options.Create(new SqlServerInboxOptions
			{
				ConnectionString = _fixture.ConnectionString,
				SchemaName = _fixture.SchemaName,
				TableName = _fixture.TableName,
			}),
			NullLogger<SqlServerInboxStore>.Instance,
			new FixedTenant("tenant-finalization"),
			Options.Create(new TenantContextOptions { RequireTenant = true }));
	}

	public async ValueTask DisposeAsync() => await _fixture.CleanupTableAsync().ConfigureAwait(false);

	[Theory]
	[InlineData(InboxAdmissionPath.Scoped)]
	[InlineData(InboxAdmissionPath.Lease)]
	[InlineData(InboxAdmissionPath.Claim)]
	public Task NotRunTheHandlerAgain_WhenTheCallerCancelsAsTheHandlerReturns(InboxAdmissionPath path) =>
		Scenario.CancelAtHandlerReturn_RunsTheHandlerOnce(_store, this, path);

	[Theory]
	[InlineData(InboxAdmissionPath.Scoped)]
	[InlineData(InboxAdmissionPath.Lease)]
	[InlineData(InboxAdmissionPath.Claim)]
	public Task ReportTheHandlersFailedResult_WhenTheCallerCancelsAsItReturns(InboxAdmissionPath path) =>
		Scenario.CancelWithFailedResult_ReportsTheHandlersResult_AndStaysRetryable(_store, this, path);

	[Theory]
	[InlineData(InboxAdmissionPath.Scoped)]
	[InlineData(InboxAdmissionPath.Lease)]
	[InlineData(InboxAdmissionPath.Claim)]
	public Task SurfaceTheHandlersException_WhenTheCallerCancelsAsItThrows(InboxAdmissionPath path) =>
		Scenario.CancelWithHandlerException_SurfacesTheHandlersException_AndStaysRetryable(_store, this, path);

	[Theory]
	[InlineData(InboxAdmissionPath.Scoped)]
	[InlineData(InboxAdmissionPath.Lease)]
	[InlineData(InboxAdmissionPath.Claim)]
	public Task RunAnUncancelledDispatchOnce(InboxAdmissionPath path) =>
		Scenario.Uncancelled_RunsOnce_AndRedeliveryIsADuplicate(_store, this, path);

	[Theory]
	[InlineData(InboxAdmissionPath.Lease)]
	[InlineData(InboxAdmissionPath.Claim)]
	public Task ReturnWithinTheBound_WhenTheFinalizingWriteNeverAnswers(InboxAdmissionPath path) =>
		Scenario.HungFinalization_ReturnsTheHandlersResultWithinTheBound(_store, path);

	[Theory]
	[InlineData(InboxAdmissionPath.Lease)]
	[InlineData(InboxAdmissionPath.Claim)]
	public Task SurfaceTheHandlersException_WhenTheFailureWriteNeverAnswers(InboxAdmissionPath path) =>
		Scenario.HungFailureWrite_SurfacesTheHandlersExceptionWithinTheBound(_store, path);

	[Theory]
	[InlineData(InboxAdmissionPath.Scoped)]
	[InlineData(InboxAdmissionPath.Lease)]
	[InlineData(InboxAdmissionPath.Claim)]
	public Task NotRunTheHandler_WhenTheCallerCancelledBeforeAdmission(InboxAdmissionPath path) =>
		Scenario.CancelledBeforeAdmission_DoesNotRunTheHandler(_store, this, path);

	[Theory]
	[InlineData(InboxAdmissionPath.Scoped, "authorization")]
	[InlineData(InboxAdmissionPath.Scoped, "validation")]
	[InlineData(InboxAdmissionPath.Lease, "authorization")]
	[InlineData(InboxAdmissionPath.Lease, "validation")]
	[InlineData(InboxAdmissionPath.Claim, "authorization")]
	[InlineData(InboxAdmissionPath.Claim, "validation")]
	public async Task AdmitARefusedKeyLater_AfterTheRetryDrainIsExhausted(InboxAdmissionPath path, string refusedBy)
	{
		Exception refusal = refusedBy == "authorization"
			? new UnauthorizedAccessException("denied")
			: new ValidationException("invalid");

		var report = await Scenario.RefusedThenAllowed_AfterTheDrainIsExhausted(_store, this, path, refusal).ConfigureAwait(false);
		TestContext.Current.TestOutputHelper?.WriteLine(report);
	}

	async Task<InboxRawRow?> IInboxRowProbe.ReadAsync(string messageId)
	{
		await using var connection = _fixture.CreateConnection();
		return await connection.QuerySingleOrDefaultAsync<InboxRawRow>(
			$"SELECT Status, MessageType, CAST(DATALENGTH(Payload) AS INT) AS PayloadLength, RetryCount, "
			+ $"CAST(CASE WHEN LeaseExpiresAtUtc IS NULL THEN 0 ELSE 1 END AS BIT) AS HasLease FROM {Table} WHERE MessageId = @MessageId",
			new { MessageId = messageId }).ConfigureAwait(false);
	}

	async Task IInboxRowProbe.ExpireLeaseAsync(string messageId)
	{
		await using var connection = _fixture.CreateConnection();
		var affected = await connection.ExecuteAsync(
			$"UPDATE {Table} SET LeaseExpiresAtUtc = DATEADD(MINUTE, -1, SYSUTCDATETIME()) WHERE MessageId = @MessageId AND LeaseExpiresAtUtc IS NOT NULL",
			new { MessageId = messageId }).ConfigureAwait(false);
		affected.ShouldBe(1);
	}

	async Task IInboxRowProbe.MakeDueForRetryAsync(string messageId)
	{
		await using var connection = _fixture.CreateConnection();
		_ = await connection.ExecuteAsync(
			$"UPDATE {Table} SET LastAttemptAt = DATEADD(HOUR, -2, SYSUTCDATETIME()), NextAttemptAt = NULL WHERE MessageId = @MessageId",
			new { MessageId = messageId }).ConfigureAwait(false);
	}

	private sealed class FixedTenant(string tenantId) : ITenantContext
	{
		public string? TenantId { get; } = tenantId;

		public bool HasTenant => true;
	}
}
