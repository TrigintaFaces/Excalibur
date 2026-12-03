// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Dapper;

using Excalibur.Dispatch;
using Excalibur.Inbox.Postgres;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using Shouldly;

using Scenario = Excalibur.Integration.Tests.Data.Inbox.InboxFinalizationUnderCallerCancellation;
using ValidationException = Excalibur.Dispatch.Exceptions.ValidationException;

#pragma warning disable CA2100 // SQL strings are safe - schema/table names are constants in test fixture

namespace Excalibur.Integration.Tests.Data.Inbox;

/// <summary>
/// Inbox finalization under caller cancellation, and what a refused message leaves, on a real Postgres.
/// See <see cref="InboxFinalizationUnderCallerCancellation"/>. Never skipped: no container is a failure.
/// </summary>
[Collection(PostgresInboxStoreTestCollection.CollectionName)]
[Trait("Category", "Integration")]
[Trait("Component", "Inbox")]
[Trait("Database", "Postgres")]
public sealed class PostgresInboxFinalizationUnderCallerCancellationShould : IAsyncLifetime, IInboxRowProbe
{
	private readonly PostgresInboxStoreContainerFixture _fixture;
	private PostgresInboxStore _store = null!;

	public PostgresInboxFinalizationUnderCallerCancellationShould(PostgresInboxStoreContainerFixture fixture) => _fixture = fixture;

	private string Table => $"\"{_fixture.SchemaName}\".\"{_fixture.TableName}\"";

	public async ValueTask InitializeAsync()
	{
		_fixture.DockerAvailable.ShouldBeTrue("Postgres container must be available - this arm is never skipped.");
		await _fixture.EnsureInitializedAsync().ConfigureAwait(false);
		await _fixture.CleanupTableAsync().ConfigureAwait(false);

		_store = new PostgresInboxStore(
			Options.Create(new PostgresInboxOptions
			{
				ConnectionString = _fixture.ConnectionString,
				SchemaName = _fixture.SchemaName,
				TableName = _fixture.TableName,
			}),
			NullLogger<PostgresInboxStore>.Instance,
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
			$"SELECT status AS Status, message_type AS MessageType, octet_length(payload) AS PayloadLength, retry_count AS RetryCount, "
			+ $"(lease_expires_at IS NOT NULL) AS HasLease FROM {Table} WHERE message_id = @MessageId",
			new { MessageId = messageId }).ConfigureAwait(false);
	}

	async Task IInboxRowProbe.ExpireLeaseAsync(string messageId)
	{
		await using var connection = _fixture.CreateConnection();
		var affected = await connection.ExecuteAsync(
			$"UPDATE {Table} SET lease_expires_at = NOW() - INTERVAL '1 minute' WHERE message_id = @MessageId AND lease_expires_at IS NOT NULL",
			new { MessageId = messageId }).ConfigureAwait(false);
		affected.ShouldBe(1);
	}

	async Task IInboxRowProbe.MakeDueForRetryAsync(string messageId)
	{
		await using var connection = _fixture.CreateConnection();
		_ = await connection.ExecuteAsync(
			$"UPDATE {Table} SET last_attempt_at = NOW() - INTERVAL '2 hours' WHERE message_id = @MessageId",
			new { MessageId = messageId }).ConfigureAwait(false);
	}

	private sealed class FixedTenant(string tenantId) : ITenantContext
	{
		public string? TenantId { get; } = tenantId;

		public bool HasTenant => true;
	}
}
