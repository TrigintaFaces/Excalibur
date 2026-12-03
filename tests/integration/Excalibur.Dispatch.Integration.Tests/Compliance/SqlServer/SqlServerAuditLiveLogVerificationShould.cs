// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Dapper;

using Excalibur.AuditLogging;
using Excalibur.Compliance;

using Microsoft.Data.SqlClient;

namespace Excalibur.Dispatch.Integration.Tests.Compliance.SqlServer;

/// <summary>
/// <see cref="AuditLiveLogVerificationArms"/> against real SQL Server, in a database left at the engine's
/// default: a reader waits for a writer's uncommitted row.
/// </summary>
[IntegrationTest]
[Collection(ContainerCollections.SqlServer)]
[Trait("Component", TestComponents.AuditLogging)]
[Trait("Infrastructure", TestInfrastructure.SqlServer)]
[Trait(TraitNames.Category, TestCategories.Integration)]
[Trait(TraitNames.Component, TestComponents.Compliance)]
public sealed class SqlServerAuditLiveLogVerificationShould : AuditLiveLogVerificationArms
{
	private readonly SqlServerFixture _fixture;
	private SqlServerAuditLiveLog _log = null!;

	public SqlServerAuditLiveLogVerificationShould(SqlServerFixture fixture) => _fixture = fixture;

	/// <inheritdoc />
	public override async ValueTask InitializeAsync()
	{
		_fixture.DockerAvailable.ShouldBeTrue(
			"SQL Server container must be available — verification of a live audit log is never skipped.");

		_log = new SqlServerAuditLiveLog(_fixture.ConnectionString);
		await base.InitializeAsync().ConfigureAwait(false);
	}

	/// <inheritdoc />
	protected override Task ResetAsync() => _log.ResetAsync();

	/// <inheritdoc />
	protected override IAuditStore CreateInstance(IAuditIntegrityStrategy integrity) =>
		_log.Build(integrity, SqlServerAuditLiveLog.Table);

	/// <inheritdoc />
	protected override Task<bool> IsAnAppendWaitingForItsChainAsync() => _log.IsAnAppendWaitingForItsChainAsync();

	/// <inheritdoc />
	protected override Task AlterActionAsync(string eventId) => _log.AlterActionAsync(eventId);

	/// <inheritdoc />
	protected override Task DeleteAsync(string eventId) => _log.DeleteAsync(eventId);

	/// <inheritdoc />
	protected override Task SwapPositionsAsync(string firstEventId, string secondEventId) =>
		_log.SwapPositionsAsync(firstEventId, secondEventId);

	/// <inheritdoc />
	protected override Task<IReadOnlyList<string>> EventIdsInWriteOrderAsync(string tenantId) =>
		_log.EventIdsInWriteOrderAsync(tenantId);
}

/// <summary>
/// <see cref="AuditHeldVerificationArms"/> against real SQL Server, in a database with
/// <c>READ_COMMITTED_SNAPSHOT</c> on: a reader does not wait for a writer, so a verification can run while an
/// append has taken its position and not committed.
/// </summary>
/// <remarks>
/// The statement gate is a view over the audit table whose filter reads one row of a gate table under a
/// locking hint, so a statement reading through it waits while the test holds that row.
/// </remarks>
[IntegrationTest]
[Collection(ContainerCollections.SqlServer)]
[Trait("Component", TestComponents.AuditLogging)]
[Trait("Infrastructure", TestInfrastructure.SqlServer)]
[Trait(TraitNames.Category, TestCategories.Integration)]
[Trait(TraitNames.Component, TestComponents.Compliance)]
public sealed class SqlServerSnapshotReadAuditLiveLogVerificationShould : AuditHeldVerificationArms
{
	private const string Database = "AuditLiveSnapshotRead";
	private const string HoldGate = $"BEGIN TRANSACTION; UPDATE [audit].[{SqlServerAuditLiveLog.Table}Gate] SET [N] = [N] + 1;";

	private readonly SqlServerFixture _fixture;
	private readonly SqlConnection?[] _gateHolders = new SqlConnection?[2];
	private SqlServerAuditLiveLog _log = null!;
	private int _holder;

	public SqlServerSnapshotReadAuditLiveLogVerificationShould(SqlServerFixture fixture) => _fixture = fixture;

	/// <inheritdoc />
	public override async ValueTask InitializeAsync()
	{
		_fixture.DockerAvailable.ShouldBeTrue(
			"SQL Server container must be available — verification of a live audit log is never skipped.");

		await using (var master = new SqlConnection(_fixture.ConnectionString))
		{
			await master.OpenAsync().ConfigureAwait(false);
			_ = await master.ExecuteAsync(
				$"""
				IF DB_ID(N'{Database}') IS NULL
				BEGIN
					CREATE DATABASE [{Database}];
					ALTER DATABASE [{Database}] SET READ_COMMITTED_SNAPSHOT ON WITH ROLLBACK IMMEDIATE;
				END
				""").ConfigureAwait(false);
		}

		_log = new SqlServerAuditLiveLog(
			new SqlConnectionStringBuilder(_fixture.ConnectionString) { InitialCatalog = Database }.ConnectionString);
		await base.InitializeAsync().ConfigureAwait(false);

		for (var i = 0; i < _gateHolders.Length; i++)
		{
			_gateHolders[i] = await _log.OpenAsync().ConfigureAwait(false);
		}
	}

	/// <inheritdoc />
	public override async ValueTask DisposeAsync()
	{
		foreach (var holder in _gateHolders)
		{
			if (holder is not null)
			{
				await holder.DisposeAsync().ConfigureAwait(false);
			}
		}

		await base.DisposeAsync().ConfigureAwait(false);
	}

	/// <inheritdoc />
	protected override Task ResetAsync() => _log.ResetAsync();

	/// <inheritdoc />
	protected override IAuditStore CreateInstance(IAuditIntegrityStrategy integrity) =>
		_log.Build(integrity, SqlServerAuditLiveLog.Table);

	/// <inheritdoc />
	protected override IAuditStore CreateGatedVerifier(IAuditIntegrityStrategy integrity) =>
		_log.Build(integrity, SqlServerAuditLiveLog.GatedView);

	/// <inheritdoc />
	protected override Task<bool> IsAnAppendWaitingForItsChainAsync() => _log.IsAnAppendWaitingForItsChainAsync();

	/// <inheritdoc />
	protected override Task AlterActionAsync(string eventId) => _log.AlterActionAsync(eventId);

	/// <inheritdoc />
	protected override Task DeleteAsync(string eventId) => _log.DeleteAsync(eventId);

	/// <inheritdoc />
	protected override Task SwapPositionsAsync(string firstEventId, string secondEventId) =>
		_log.SwapPositionsAsync(firstEventId, secondEventId);

	/// <inheritdoc />
	protected override Task<IReadOnlyList<string>> EventIdsInWriteOrderAsync(string tenantId) =>
		_log.EventIdsInWriteOrderAsync(tenantId);

	/// <inheritdoc />
	protected override async Task<IAsyncDisposable> ReopenAsInFlightAsync(string eventId) =>
		await _log.ReopenAsInFlightAsync(eventId).ConfigureAwait(false);

	/// <inheritdoc />
	protected override async Task<IAsyncDisposable> ReopenAsInFlightHoldingItsChainAsync(
		string eventId, string tenantId, string application) =>
		await _log.ReopenAsInFlightHoldingItsChainAsync(eventId, tenantId, application).ConfigureAwait(false);

	/// <inheritdoc />
	protected override async Task CommitInFlightAsync(IAsyncDisposable inFlight) =>
		await ((SqlServerAuditLiveLog.InFlightAppend)inFlight).Transaction!.CommitAsync().ConfigureAwait(false);

	/// <inheritdoc />
	protected override async Task CloseGateAsync() =>
		_ = await _gateHolders[_holder]!.ExecuteAsync(HoldGate).ConfigureAwait(false);

	/// <inheritdoc />
	protected override async Task<bool> WaitForAStatementAtTheGateAsync(Task verification)
	{
		var waiting = false;
		await WaitUntilAsync(async () =>
		{
			if (verification.IsCompleted)
			{
				return true;
			}

			waiting = await _log.IsWaitingAtGateAsync(reader: true).ConfigureAwait(false);
			return waiting;
		}).ConfigureAwait(false);

		return waiting;
	}

	/// <inheritdoc />
	protected override async Task LetOneStatementThroughAsync()
	{
		// The other holder queues behind the waiting statement, so when this holder lets go the statement
		// passes and the gate is closed again before the next one can arrive.
		var next = 1 - _holder;
		var closing = _gateHolders[next]!.ExecuteAsync(HoldGate);
		await WaitUntilAsync(() => _log.IsWaitingAtGateAsync(reader: false)).ConfigureAwait(false);

		_ = await _gateHolders[_holder]!.ExecuteAsync("COMMIT TRANSACTION;").ConfigureAwait(false);
		_ = await closing.ConfigureAwait(false);
		_holder = next;
	}

	/// <inheritdoc />
	protected override async Task OpenGateAsync() =>
		_ = await _gateHolders[_holder]!.ExecuteAsync("COMMIT TRANSACTION;").ConfigureAwait(false);
}
