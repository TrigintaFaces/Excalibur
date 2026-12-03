// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Microsoft.Data.SqlClient;

using Testcontainers.MsSql;

using Tests.Shared.Fixtures;
using Tests.Shared.Helpers;
using Tests.Shared.Infrastructure;

#pragma warning disable CA2100 // SQL strings are safe - the DDL is the shipped product script; DELETE targets constant identifiers

namespace Excalibur.Integration.Tests.Data.Saga;

/// <summary>
/// SQL Server TestContainers fixture for <c>SqlServerSagaTimeoutStore</c>, provisioned from the
/// <b>shipped</b> <c>Excalibur.Saga.SqlServer/Scripts/SagaTimeouts.sql</c>.
/// </summary>
/// <remarks>
/// The schema is created by executing the same script the package ships to consumers. A fixture that
/// carries its own copy certifies the store against a table no consumer has, and the drift is invisible
/// until production. Reading the shipped script makes that drift impossible: if the script is wrong these
/// tests fail; if it changes they follow.
/// </remarks>
public sealed class SqlServerSagaTimeoutStoreContainerFixture : ContainerFixtureBase
{
	private MsSqlContainer? _container;
	private readonly OneTimeInitializer _initializer = new();

	/// <summary>Gets the schema name (the store's default).</summary>
	public string SchemaName { get; } = "dbo";

	/// <summary>Gets the table name (the store's default).</summary>
	public string TableName { get; } = "SagaTimeouts";

	/// <summary>Gets the connection string for the container.</summary>
	public string ConnectionString => _container?.GetConnectionString()
		?? throw new InvalidOperationException("Container not initialized");

	/// <inheritdoc/>
	protected override TimeSpan ContainerStartTimeout => TimeSpan.FromMinutes(6);

	/// <inheritdoc/>
	protected override async Task InitializeContainerAsync(CancellationToken cancellationToken)
	{
		_container = new MsSqlBuilder()
			// Pinned, like the other 29 SQL Server fixtures. Without this the builder falls back to the
			// Testcontainers default, which is thirteen cumulative updates behind what every sibling
			// suite runs -- so this one suite tested a different engine, and a CU-specific behavioural
			// difference here would reproduce nowhere else.
			.WithImage(TestContainerImages.SqlServer2022)
			.WithBoundedMemory()
			.WithName($"mssql-sagatimeout-test-{Guid.NewGuid():N}")
			.WithCleanUp(true)
			.Build();

		await _container.StartAsync(cancellationToken).ConfigureAwait(false);
	}

	/// <summary>Creates the timeouts table by executing the shipped DDL script.</summary>
	public Task EnsureInitializedAsync() => _initializer.RunAsync(InitializeSchemaAsync);

	/// <summary>
	/// Provisions the schema. Runs once, through <see cref="OneTimeInitializer"/>, so a failure
	/// here is rethrown to every later caller instead of being retried against a database this
	/// call already half-provisioned.
	/// </summary>
	private async Task InitializeSchemaAsync()
	{
		await using var connection = new SqlConnection(ConnectionString);
		await connection.OpenAsync().ConfigureAwait(false);

		// The shipped script deliberately has no GO. Its stamp variable must stay in this batch.
		await ExecuteShippedSchemaAsync(connection, CancellationToken.None).ConfigureAwait(false);
	}

	/// <summary>Executes the exact shipped default provisioning script on an already selected session.</summary>
	internal static async Task ExecuteShippedSchemaAsync(SqlConnection connection, CancellationToken cancellationToken)
	{
		var sql = await File.ReadAllTextAsync(ResolveShippedScriptPath(), cancellationToken).ConfigureAwait(false);
		await using var command = new SqlCommand(sql, connection);
		await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
	}

	/// <summary>Removes all rows between tests.</summary>
	/// <summary>
	/// Applies every shipped saga script the ordinary timer-recovery profile needs, from the package's own files.
	/// </summary>
	public Task EnsureRecoverySchemaAsync() => _recoveryInitializer.RunAsync(async () =>
	{
		await EnsureInitializedAsync().ConfigureAwait(false);
		await using var connection = new SqlConnection(ConnectionString);
		await connection.OpenAsync().ConfigureAwait(false);
		foreach (var script in RecoveryScripts)
		{
			foreach (var batch in ShippedSchemaScript.ReadSqlCmdBatches(script))
			{
				await ExecuteAsync(connection, batch).ConfigureAwait(false);
			}
		}
	});

	/// <summary>Removes every saga, timeout and timer-recovery row the arms wrote, keeping the schema.</summary>
	public async Task CleanupRecoveryAsync()
	{
		await using var connection = new SqlConnection(ConnectionString);
		await connection.OpenAsync().ConfigureAwait(false);
		foreach (var table in new[]
		{
			"dispatch.SagaTimerRecoveryResults", "dispatch.SagaTimerRecoveryTokens", "dispatch.SagaTimerRecoveryTimers",
			"dispatch.SagaTimerRecoveryScopes", "dbo.SagaTimeouts", "dispatch.sagas",
		})
		{
			await ExecuteAsync(connection, $"IF OBJECT_ID(N'{table}',N'U') IS NOT NULL DELETE FROM {table};").ConfigureAwait(false);
		}
	}

	/// <summary>Counts the timer-recovery rows retained for one saga scope.</summary>
	public async Task<int> CountRecoveryTimerRowsAsync(Guid sagaId)
	{
		await using var connection = new SqlConnection(ConnectionString);
		await connection.OpenAsync().ConfigureAwait(false);
		await using var command = new SqlCommand(
			"SELECT COUNT(*) FROM dispatch.SagaTimerRecoveryTimers t JOIN dispatch.SagaTimerRecoveryScopes s ON s.ScopeId=t.ScopeId WHERE s.SagaId=@Saga",
			connection);
		_ = command.Parameters.AddWithValue("Saga", sagaId);
		return (int)(await command.ExecuteScalarAsync().ConfigureAwait(false))!;
	}

	private static readonly string[] RecoveryScripts =
	[
		"src/Excalibur/Excalibur.Saga.SqlServer/Scripts/01-SagaSchema.sql",
		"src/Excalibur/Excalibur.Saga.SqlServer/Scripts/03-SagaDurableEffects.sql",
		"src/Excalibur/Excalibur.Saga.SqlServer/Scripts/04-SagaTimeoutAuthority.sql",
		"src/Excalibur/Excalibur.Saga.SqlServer/Scripts/05-SagaTimerRecoveryState.sql",
		"src/Excalibur/Excalibur.Saga.SqlServer/Scripts/06-SagaTimerRecovery.sql",
		"src/Excalibur/Excalibur.Saga.SqlServer/Scripts/07-SagaTimeoutFailureHolds.sql",
	];

	private readonly OneTimeInitializer _recoveryInitializer = new();

	public async Task CleanupTableAsync()
	{
		await using var connection = new SqlConnection(ConnectionString);
		await connection.OpenAsync().ConfigureAwait(false);
		await ExecuteAsync(connection, $"DELETE FROM [{SchemaName}].[{TableName}]").ConfigureAwait(false);
	}

	/// <summary>
	/// Locates the shipped script by walking up to the repository root. Fails loudly rather than falling
	/// back to an inline copy: a missing product script is the defect, not a reason to invent a schema.
	/// </summary>
	private static string ResolveShippedScriptPath()
	{
		const string RelativePath = "src/Excalibur/Excalibur.Saga.SqlServer/Scripts/SagaTimeouts.sql";

		var directory = new DirectoryInfo(AppContext.BaseDirectory);
		while (directory is not null)
		{
			var candidate = Path.Combine(directory.FullName, RelativePath.Replace('/', Path.DirectorySeparatorChar));
			if (File.Exists(candidate))
			{
				return candidate;
			}

			directory = directory.Parent;
		}

		throw new FileNotFoundException(
			$"The shipped SQL Server saga-timeout DDL was not found by walking up from '{AppContext.BaseDirectory}' "
			+ $"looking for '{RelativePath}'. The conformance fixture provisions its schema from the script the "
			+ "package ships; it deliberately does not carry its own copy.");
	}

	private static async Task ExecuteAsync(SqlConnection connection, string sql)
	{
		await using var command = connection.CreateCommand();
		command.CommandText = sql;
		_ = await command.ExecuteNonQueryAsync().ConfigureAwait(false);
	}

	/// <inheritdoc/>
	protected override async Task DisposeContainerAsync(CancellationToken cancellationToken)
	{
		if (_container is not null)
		{
			await _container.DisposeAsync().ConfigureAwait(false);
			_container = null;
		}
	}
}
