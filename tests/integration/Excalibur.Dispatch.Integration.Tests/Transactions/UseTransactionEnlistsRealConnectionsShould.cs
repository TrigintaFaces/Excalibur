// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Data.Common;

using Excalibur.Dispatch.Delivery;

using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

using Npgsql;

using Tests.Shared.Helpers;

// Every statement here is built from constants in this file; no input reaches the command text.
#pragma warning disable CA2100

namespace Excalibur.Dispatch.Integration.Tests.Transactions;

/// <summary>
/// Proves against a real server that a connection a handler opens takes part in the transaction
/// <c>UseTransaction()</c> starts: what the handler wrote is there after it succeeds and gone after it throws.
/// </summary>
/// <remarks>
/// <para>
/// A unit arm can show that a transaction is ambient and how it ended. It cannot show that a database
/// honoured it: enlistment is the ADO.NET provider's act, performed when a connection opens, and only a
/// row that is or is not there afterwards measures it. Each arm reads the table back over a separate
/// connection, outside any transaction.
/// </para>
/// <para>
/// The handler opens its connection twice in a row, the shape the documentation shows. Both writes must
/// land or neither: the second connection joins the transaction the first one started.
/// </para>
/// </remarks>
public abstract class UseTransactionEnlistsRealConnectionsShould : IAsyncLifetime
{
	private const string Table = "use_transaction_enlistment_probe";

	/// <summary>Creates a connection to the server under test.</summary>
	/// <returns>An unopened connection.</returns>
	protected abstract DbConnection CreateConnection();

	/// <inheritdoc />
	public async ValueTask InitializeAsync()
	{
		await ExecuteAsync($"DROP TABLE IF EXISTS {Table}");
		await ExecuteAsync($"CREATE TABLE {Table} (id VARCHAR(64) NOT NULL PRIMARY KEY)");
	}

	/// <inheritdoc />
	public ValueTask DisposeAsync() => ValueTask.CompletedTask;

	/// <summary>Both writes are there after the handler succeeds.</summary>
	[Fact]
	public async Task Commit_what_the_handler_wrote_when_it_succeeds()
	{
		using var host = Build();

		var result = await DispatchAsync(host, new Write("committed", Fail: false));

		result.Succeeded.ShouldBeTrue(result.ErrorMessage);
		(await CountAsync("committed")).ShouldBe(2);
	}

	/// <summary>Neither write is there after the handler throws.</summary>
	[Fact]
	public async Task Roll_back_what_the_handler_wrote_when_it_throws()
	{
		using var host = Build();

		try
		{
			var result = await DispatchAsync(host, new Write("rolled-back", Fail: true));
			result.Succeeded.ShouldBeFalse();
		}
		catch (InvalidOperationException ex) when (ex.Message == Write.Failure)
		{
			// Whether the failure is returned or thrown is the dispatcher's business, not this arm's.
		}

		(await CountAsync("rolled-back")).ShouldBe(0);
	}

	/// <summary>
	/// CONTROL: without <c>UseTransaction()</c> the same failing handler leaves its rows behind, so the arm
	/// above is measuring the transaction and not a handler that never wrote.
	/// </summary>
	[Fact]
	public async Task Leave_the_rows_behind_when_no_transaction_is_configured()
	{
		using var host = Build(useTransaction: false);

		try
		{
			_ = await DispatchAsync(host, new Write("no-transaction", Fail: true));
		}
		catch (InvalidOperationException ex) when (ex.Message == Write.Failure)
		{
		}

		(await CountAsync("no-transaction")).ShouldBe(2);
	}

	private static async Task<IMessageResult> DispatchAsync(IHost host, Write message)
	{
		using var scope = host.Services.CreateScope();
		var dispatcher = scope.ServiceProvider.GetRequiredService<IDispatcher>();
		var context = scope.ServiceProvider.GetRequiredService<IMessageContextFactory>().CreateContext();

		return await dispatcher.DispatchAsync(message, context, TestContext.Current.CancellationToken);
	}

	private IHost Build(bool useTransaction = true) =>
		StartupComposition.Build(services =>
		{
			_ = services.AddSingleton<Func<DbConnection>>(CreateConnection);
			_ = services.AddActionHandler<Write, WriteHandler>(ServiceLifetime.Transient);
			_ = services.AddDispatch(dispatch =>
			{
				if (useTransaction)
				{
					_ = dispatch.UseTransaction();
				}
			});
		});

	private async Task ExecuteAsync(string sql)
	{
		await using var connection = CreateConnection();
		await connection.OpenAsync(TestContext.Current.CancellationToken);
		await using var command = connection.CreateCommand();
		command.CommandText = sql;
		_ = await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
	}

	private async Task<int> CountAsync(string prefix)
	{
		await using var connection = CreateConnection();
		await connection.OpenAsync(TestContext.Current.CancellationToken);
		await using var command = connection.CreateCommand();
		command.CommandText = $"SELECT COUNT(*) FROM {Table} WHERE id LIKE '{prefix}-%'";

		return Convert.ToInt32(
			await command.ExecuteScalarAsync(TestContext.Current.CancellationToken),
			System.Globalization.CultureInfo.InvariantCulture);
	}

	private sealed record Write(string Prefix, bool Fail) : IDispatchAction
	{
		public const string Failure = "the handler failed after writing";
	}

	private sealed class WriteHandler(Func<DbConnection> connections) : IActionHandler<Write>
	{
		public async ValueTask HandleAsync(Write action, IMessageContext context, CancellationToken cancellationToken)
		{
			await InsertAsync($"{action.Prefix}-1", cancellationToken);
			await InsertAsync($"{action.Prefix}-2", cancellationToken);

			if (action.Fail)
			{
				throw new InvalidOperationException(Write.Failure);
			}
		}

		private async Task InsertAsync(string id, CancellationToken cancellationToken)
		{
			await using var connection = connections();
			await connection.OpenAsync(cancellationToken);
			await using var command = connection.CreateCommand();
			command.CommandText = $"INSERT INTO {Table} (id) VALUES ('{id}')";
			_ = await command.ExecuteNonQueryAsync(cancellationToken);
		}
	}
}

/// <summary>The arms against SQL Server, through Microsoft.Data.SqlClient.</summary>
/// <param name="fixture">The shared SQL Server container.</param>
[Collection(ContainerCollections.SqlServer)]
[Trait("Category", "Integration")]
[Trait("Component", "Core")]
[Trait("Database", "SqlServer")]
public sealed class SqlServerUseTransactionEnlistsRealConnectionsShould(SqlServerFixture fixture)
	: UseTransactionEnlistsRealConnectionsShould
{
	/// <inheritdoc />
	protected override DbConnection CreateConnection() => new SqlConnection(fixture.ConnectionString);
}

/// <summary>The arms against PostgreSQL, through Npgsql.</summary>
/// <param name="fixture">The shared PostgreSQL container.</param>
[Collection(ContainerCollections.Postgres)]
[Trait("Category", "Integration")]
[Trait("Component", "Core")]
[Trait("Database", "Postgres")]
public sealed class PostgresUseTransactionEnlistsRealConnectionsShould(PostgresFixture fixture)
	: UseTransactionEnlistsRealConnectionsShould
{
	/// <inheritdoc />
	protected override DbConnection CreateConnection() => new NpgsqlConnection(fixture.ConnectionString);
}
