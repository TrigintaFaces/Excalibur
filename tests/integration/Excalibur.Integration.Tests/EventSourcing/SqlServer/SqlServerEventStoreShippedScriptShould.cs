// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Microsoft.Data.SqlClient;

using Testcontainers.MsSql;

using Tests.Shared.Fixtures;
using Tests.Shared.Helpers;
using Tests.Shared.Infrastructure;

namespace Excalibur.Integration.Tests.EventSourcing.SqlServer;

/// <summary>
/// The shipped event-store DDL applies under the session state <c>sqlcmd</c> leaves behind, and the
/// natural keys it creates keep a padded identity DISTINCT from its unpadded neighbour.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why trailing spaces are an identity concern at all.</b> A binary collation does NOT disable ANSI
/// trailing-blank padding in <c>=</c>. Measured on SQL Server 2022: inserting <c>'acme'</c> then
/// <c>'acme '</c> into a UNIQUE index over a bare <c>NVARCHAR … BIN2</c> column is REJECTED as a
/// duplicate, because the index collapses the pad. Two identities differing only by a trailing space
/// would then share one key, and the collision would reach the caller as an ordinary
/// optimistic-concurrency conflict -- which is to say silently, and a retry re-probes and collides again
/// so it never converges. The four <c>PERSISTED DATALENGTH</c> columns inside the keys are what prevent
/// that: they make the two identities distinct rows rather than one contested key.
/// </para>
/// <para>
/// <b>Why those columns are not replaceable by a CHECK constraint, which is the attractive mistake.</b>
/// A <c>CHECK</c> making a padded value unstorable also prevents the collapse, and it is a different
/// CONTRACT: it REFUSES the padded identity instead of isolating it. The store supports
/// <c>AppendAsync("s ", "Order ", …)</c> today, and refusing it reddens arms across tenant isolation,
/// stream identity, the bounded stream reader and co-located sharding. It also only ever covered this
/// one table -- the snapshot, cursor-map and projection schemas isolate by length column -- so the
/// substitution left one table refusing what three tables distinguish.
/// </para>
/// <para>
/// <b>And the obvious spelling of that CHECK does not even work</b>, which is worth recording because it
/// reads as correct: <c>CHECK (RTRIM(col) = col)</c> is SATISFIED by <c>'acme '</c>, because <c>=</c> pads
/// both sides before comparing. Only comparing byte lengths discriminates.
/// </para>
/// <para>
/// <b>What an indexed computed column costs, and why the first arm exists.</b> SQL Server refuses to
/// create an index or constraint over a computed column unless <c>QUOTED_IDENTIFIER</c> is ON, and
/// <c>sqlcmd</c> leaves it OFF. Without an explicit <c>SET</c> inside the script, a consumer applying it
/// by hand gets <c>Msg 1934</c> and NO TABLE AT ALL, while every path we execute it on works -- the
/// ADO.NET client turns the option ON when it opens a connection. That, not the length columns, was the
/// reason the script was unapplicable by hand.
/// </para>
/// <para>
/// <b>RED by construction, three ways.</b> Remove <c>SET QUOTED_IDENTIFIER ON</c> from
/// <c>src/Excalibur/Excalibur.EventSourcing.SqlServer/Scripts/001_CreateEventStoreSchema.sql</c> and
/// <see cref="Apply_UnderQuotedIdentifierOff_BecauseTheScriptSetsItItself"/> goes red with zero tables.
/// Drop any <c>*Length</c> term from <c>UQ_EventStoreEvents_Identity</c> and
/// <see cref="KeepAPaddedIdentityDistinctFromItsUnpaddedNeighbour"/> goes red with a duplicate-key
/// violation. Drop <c>TenantId</c> from <c>UQ_EventStoreEvents_Stream</c> and
/// <see cref="Admit_TwoTenants_SharingAnAggregateIdAndVersion"/> goes red.
/// </para>
/// <para>
/// The schema is provisioned from the SHIPPED script via <see cref="ShippedSchemaScript"/> rather than an
/// inline copy, so this cannot pass against a fixture schema that differs from the one consumers receive.
/// </para>
/// </remarks>
[Trait("Category", "Integration")]
[Trait("Database", "SqlServer")]
[Trait("Component", "EventStore")]
public sealed class SqlServerEventStoreShippedScriptShould : IAsyncLifetime
{
	private const string ShippedScript =
		"src/Excalibur/Excalibur.EventSourcing.SqlServer/Scripts/001_CreateEventStoreSchema.sql";

	private MsSqlContainer? _container;
	private string? _connectionString;
	private readonly RequiredContainer _requiredContainer = new("SQL Server (Docker)");
	private int _position;

	public async ValueTask InitializeAsync()
	{
		try
		{
			_container = new MsSqlBuilder()
				.WithBoundedMemory()
				.WithImage(TestContainerImages.SqlServer2022)
				.Build();

			await _container.StartAsync().ConfigureAwait(false);
			_connectionString = _container.GetConnectionString();
			_requiredContainer.MarkStarted();
		}
		catch (Exception ex)
		{
			throw _requiredContainer.Failed(ex);
		}
	}

	public async ValueTask DisposeAsync()
	{
		if (_container is not null)
		{
			await _container.DisposeAsync().ConfigureAwait(false);
		}
	}

	/// <summary>
	/// The shipped script applies on a session where <c>QUOTED_IDENTIFIER</c> is OFF -- the state
	/// <c>sqlcmd</c> leaves it in, and the state in which an indexed computed column raises
	/// <c>Msg 1934</c> and silently creates nothing. It applies because the script sets the option
	/// itself; the point of the arm is that the script does not rely on the caller having set it.
	/// </summary>
	/// <remarks>
	/// A driver connection cannot be used as-is to measure this: <c>Microsoft.Data.SqlClient</c> turns
	/// <c>QUOTED_IDENTIFIER</c> ON when it opens, so in-process provisioning never sees the defect and a
	/// test that merely applied the script would have stayed green throughout. The setting is turned back
	/// OFF explicitly here so the arm reproduces the consumer's tool rather than ours.
	/// </remarks>
	[Fact]
	public async Task Apply_UnderQuotedIdentifierOff_BecauseTheScriptSetsItItself()
	{
		_requiredContainer.Require();

		await using var connection = new SqlConnection(_connectionString);
		await connection.OpenAsync().ConfigureAwait(false);

		await ExecuteAsync(connection, "SET QUOTED_IDENTIFIER OFF;").ConfigureAwait(false);

		// CONTROL on the instrument, asserted before the script runs: with the setting OFF, an indexed
		// computed column MUST be refused. If it is not, this session is not in the state sqlcmd leaves
		// behind, and the assertion below would pass for a script that still required the caller to set
		// the option -- which is the whole defect.
		var control = await Record.ExceptionAsync(() => ExecuteAsync(
			connection,
			"""
			CREATE TABLE dbo.QiControl (
			    T    NVARCHAR(64) NOT NULL,
			    TLen AS DATALENGTH(T) PERSISTED,
			    CONSTRAINT UQ_QiControl UNIQUE (T, TLen));
			""")).ConfigureAwait(false);

		_ = control.ShouldNotBeNull(
			"with QUOTED_IDENTIFIER OFF, SQL Server must refuse an index over a computed column. It did "
			+ "not, so this session is not actually in the state sqlcmd leaves it in and the assertion "
			+ "below would pass for a script that still required the setting.");
		control.Message.ShouldContain(
			"QUOTED_IDENTIFIER",
			Case.Insensitive,
			$"expected the computed-column refusal, got: {control.Message}");

		foreach (var batch in ShippedSchemaScript.ReadSqlCmdBatches(ShippedScript))
		{
			await ExecuteAsync(connection, batch).ConfigureAwait(false);
		}

		var tables = await ScalarAsync(
			connection,
			"SELECT COUNT(*) FROM sys.tables WHERE name IN (N'EventStoreEvents', N'EventStoreEventsPosition');")
			.ConfigureAwait(false);

		tables.ShouldBe(
			2,
			"the shipped script must create both tables under a session with QUOTED_IDENTIFIER OFF. A "
			+ "consumer applying it with sqlcmd gets exactly this session, and without the script's own "
			+ "SET the indexed computed columns fail with Msg 1934 and leave no table at all.");

		// The length columns are the mechanism the next two arms depend on, so pin their presence here
		// rather than inferring it: a script that dropped them would still create both tables, and this
		// arm would stay green while the identity guarantee was gone.
		var computed = await ScalarAsync(
			connection,
			"SELECT COUNT(*) FROM sys.computed_columns WHERE object_id = OBJECT_ID(N'dbo.EventStoreEvents');")
			.ConfigureAwait(false);

		computed.ShouldBe(
			4,
			"the four PERSISTED DATALENGTH columns are what keep a padded identity distinct inside the "
			+ "natural keys. Fewer means the keys have stopped discriminating.");
	}

	/// <summary>
	/// A padded identity and its unpadded neighbour are two identities, and the natural keys must hold
	/// both. Without the length terms the unique index collapses the pad and refuses the second as a
	/// duplicate -- reported to the caller as a concurrency conflict it can never resolve.
	/// </summary>
	[Theory]
	[InlineData("TenantId")]
	[InlineData("EventId")]
	[InlineData("AggregateId")]
	[InlineData("AggregateType")]
	public async Task KeepAPaddedIdentityDistinctFromItsUnpaddedNeighbour(string column)
	{
		_requiredContainer.Require();

		await using var connection = await OpenProvisionedAsync().ConfigureAwait(false);

		// CONTROL, asserted first: the unpadded row this arm pads must itself be storable. Without it an
		// acceptance below could mean the table accepts anything, and a rejection could be any constraint
		// at all -- so the arm would pass while measuring nothing about padding.
		var baseline = await Record.ExceptionAsync(
			() => InsertAsync(connection, column, pad: false, version: 1)).ConfigureAwait(false);
		baseline.ShouldBeNull(
			$"the unpadded row must insert, or this arm proves nothing about {column}");

		// THE VERSION DEPENDS ON WHICH KEY CARRIES THE COLUMN, and getting it wrong makes the arm fail
		// for the wrong reason rather than go vacuous -- measured, not reasoned: at a fixed version the
		// EventId case was refused by UQ_EventStoreEvents_Stream with the duplicate key
		// "(order-1, 14, Order, 10, 1, acme, 8)", because EventId is not a term of that key, so the two
		// rows were identical on it. The two keys therefore need opposite arrangements:
		//
		//   UQ_..._Stream    (AggregateId, AggregateType, Version, TenantId + lengths)
		//       AggregateId / AggregateType / TenantId -> hold the version FIXED, or the padded row
		//       collides with nothing and the arm passes with the length terms removed.
		//   UQ_..._Identity  (TenantId, EventId + lengths)
		//       EventId -> VARY the version, so the stream key is satisfied and the identity key is the
		//       only constraint left that can refuse the pad.
		var paddedVersion = string.Equals(column, "EventId", StringComparison.Ordinal) ? 2 : 1;
		var padded = await Record.ExceptionAsync(
			() => InsertAsync(connection, column, pad: true, version: paddedVersion)).ConfigureAwait(false);

		padded.ShouldBeNull(
			$"a trailing space on {column} is a DISTINCT identity and must be storable alongside its "
			+ "unpadded neighbour. If this is a duplicate-key violation, a *Length term has been dropped "
			+ "from the natural key and the index is collapsing the pad; if it names an Unpadded CHECK "
			+ "constraint, the schema has been changed to refuse padding instead of isolating it, which "
			+ "is a different contract from the one the store implements.");

		var stored = await ScalarAsync(
			connection,
			"SELECT COUNT(*) FROM dbo.EventStoreEvents;").ConfigureAwait(false);

		stored.ShouldBe(2, "both identities must be present, not one row silently standing for both");
	}

	/// <summary>
	/// The liveness half: the keys must still admit every legitimate row, and still refuse a real
	/// duplicate. A schema that refused everything would satisfy the isolation arms above and be useless;
	/// one that accepted everything would satisfy them too and lose optimistic concurrency.
	/// </summary>
	[Fact]
	public async Task Admit_TwoTenants_SharingAnAggregateIdAndVersion()
	{
		_requiredContainer.Require();

		await using var connection = await OpenProvisionedAsync().ConfigureAwait(false);

		await InsertAsync(connection, column: null, pad: false, tenant: "acme", aggregate: "order-1", version: 1)
			.ConfigureAwait(false);

		var other = await Record.ExceptionAsync(() => InsertAsync(
			connection, column: null, pad: false, tenant: "globex", aggregate: "order-1", version: 1))
			.ConfigureAwait(false);

		other.ShouldBeNull(
			"two tenants must be able to use the same natural aggregate id at the same version: the "
			+ "tenant is part of stream identity, so the stream key must not make them collide.");

		// And the key is still a key: the SAME tenant repeating that stream and version must collide.
		var duplicate = await Record.ExceptionAsync(() => InsertAsync(
			connection, column: null, pad: false, tenant: "acme", aggregate: "order-1", version: 1))
			.ConfigureAwait(false);

		_ = duplicate.ShouldNotBeNull(
			"the stream key must still refuse a second append at the same version for the same tenant, "
			+ "which is the optimistic-concurrency guarantee itself.");
	}

	private async Task<SqlConnection> OpenProvisionedAsync()
	{
		var connection = new SqlConnection(_connectionString);
		await connection.OpenAsync().ConfigureAwait(false);

		foreach (var batch in ShippedSchemaScript.ReadSqlCmdBatches(ShippedScript))
		{
			await ExecuteAsync(connection, batch).ConfigureAwait(false);
		}

		return connection;
	}

	private Task InsertAsync(
		SqlConnection connection,
		string? column,
		bool pad,
		string tenant = "acme",
		string aggregate = "order-1",
		long version = 1)
	{
		var position = Interlocked.Increment(ref _position);
		var suffix = pad ? " " : string.Empty;

		var values = new Dictionary<string, string>(StringComparer.Ordinal)
		{
			["TenantId"] = tenant,
			// EventId is held FIXED only when it is the column being padded, so the two rows differ by
			// the pad alone and UQ_..._Identity is the constraint under test. For every other column it
			// must be UNIQUE per insert: UQ_..._Identity is (TenantId, EventId) plus their lengths, so a
			// shared EventId would make the second insert a duplicate on THAT key -- an arm that looked
			// like a pad-collapse failure while the stream key was never consulted at all.
			["EventId"] = string.Equals(column, "EventId", StringComparison.Ordinal) ? "evt-1" : $"evt-{position}",
			["AggregateId"] = aggregate,
			["AggregateType"] = "Order",
		};

		if (column is not null)
		{
			values[column] += suffix;
		}

		const string Sql = """
			INSERT INTO dbo.EventStoreEvents
			    (Position, EventId, BatchFirstPosition, BatchEventCount, AppendKind,
			     AggregateId, AggregateType, EventType, Version, Timestamp, TenantId)
			VALUES
			    (@position, @eventId, @position, 1, 0,
			     @aggregateId, @aggregateType, N'Created', @version, SYSDATETIMEOFFSET(), @tenantId);
			""";

		var command = new SqlCommand(Sql, connection);
		_ = command.Parameters.AddWithValue("@position", position);
		_ = command.Parameters.AddWithValue("@eventId", values["EventId"]);
		_ = command.Parameters.AddWithValue("@aggregateId", values["AggregateId"]);
		_ = command.Parameters.AddWithValue("@aggregateType", values["AggregateType"]);
		_ = command.Parameters.AddWithValue("@tenantId", values["TenantId"]);
		_ = command.Parameters.AddWithValue("@version", version);

		return RunAndDisposeAsync(command);
	}

	private static async Task RunAndDisposeAsync(SqlCommand command)
	{
		await using (command.ConfigureAwait(false))
		{
			_ = await command.ExecuteNonQueryAsync().ConfigureAwait(false);
		}
	}

	private static async Task ExecuteAsync(SqlConnection connection, string sql)
	{
#pragma warning disable CA2100 // The SQL is the shipped script or a literal in this fixture.
		await using var command = new SqlCommand(sql, connection);
#pragma warning restore CA2100
		command.CommandTimeout = 60;
		_ = await command.ExecuteNonQueryAsync().ConfigureAwait(false);
	}

	private static async Task<int> ScalarAsync(SqlConnection connection, string sql)
	{
#pragma warning disable CA2100 // The SQL is a literal in this fixture.
		await using var command = new SqlCommand(sql, connection);
#pragma warning restore CA2100
		return Convert.ToInt32(
			await command.ExecuteScalarAsync().ConfigureAwait(false),
			System.Globalization.CultureInfo.InvariantCulture);
	}
}
