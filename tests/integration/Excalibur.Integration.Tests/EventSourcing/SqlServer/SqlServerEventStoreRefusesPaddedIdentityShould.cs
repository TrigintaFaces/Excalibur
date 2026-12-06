// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Microsoft.Data.SqlClient;

using Testcontainers.MsSql;

using Tests.Shared.Fixtures;
using Tests.Shared.Helpers;
using Tests.Shared.Infrastructure;

namespace Excalibur.Integration.Tests.EventSourcing.SqlServer;

/// <summary>
/// The shipped event-store DDL makes a trailing space on any identity column UNSTORABLE, and applies
/// under a session with <c>QUOTED_IDENTIFIER OFF</c>.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why a trailing space is an identity defect and not a cosmetic one.</b> A binary collation does NOT
/// disable ANSI trailing-blank padding in <c>=</c>. Measured on SQL Server 2022: inserting <c>'acme'</c>
/// then <c>'acme '</c> into a UNIQUE index over an <c>NVARCHAR … BIN2</c> column is REJECTED as a
/// duplicate, because the index collapses the pad. Two tenants differing only by a trailing space
/// therefore share one key: on <c>UQ_EventStoreEvents_Identity</c> tenant <c>'acme '</c> cannot append an
/// <c>EventId</c> that tenant <c>'acme'</c> already used, and on <c>UQ_EventStoreEvents_Stream</c> one
/// tenant blocks another's version. Both surface to the caller as an ordinary optimistic-concurrency
/// conflict, which is to say silently, and a retry re-probes and collides again so it never converges.
/// </para>
/// <para>
/// <b>Why the CHECK and not a length column in the key.</b> An earlier revision of the script carried four
/// PERSISTED <c>DATALENGTH</c> computed columns inside the keys. That also prevented the collapse, and it
/// cost two things: it widened both natural keys and the stream index, and -- because SQL Server requires
/// <c>SET QUOTED_IDENTIFIER ON</c> to index a computed column, which <c>sqlcmd</c> leaves OFF by default --
/// it made the shipped script fail with <c>Msg 1934</c> and create NO TABLE AT ALL for anyone applying it
/// by hand. Making the padded value unstorable is strictly stronger for identity (the collapse becomes
/// unreachable rather than merely distinguished) and needs no session setting, which is what the second
/// arm here pins.
/// </para>
/// <para>
/// <b>The obvious spelling of the CHECK does not work</b>, which is why this arm exists rather than a code
/// read: <c>CHECK (RTRIM(col) = col)</c> is SATISFIED by <c>'acme '</c>, because <c>=</c> pads both sides
/// before comparing. Only comparing byte lengths discriminates. A fixture asserting the naive form would
/// be green against a schema that stores padded values.
/// </para>
/// <para>
/// <b>RED by construction, two ways.</b> Drop any
/// <c>CK_EventStoreEvents_*Unpadded</c> constraint from
/// <c>src/Excalibur/Excalibur.EventSourcing.SqlServer/Scripts/001_CreateEventStoreSchema.sql</c> and that
/// column's safety arm goes red. Re-add a <c>PERSISTED</c> computed column and index it, and
/// <see cref="Apply_TheShippedScript_UnderQuotedIdentifierOff"/> goes red with <c>Msg 1934</c>.
/// </para>
/// <para>
/// The schema is provisioned from the SHIPPED script via <see cref="ShippedSchemaScript"/> rather than an
/// inline copy, so this cannot pass against a fixture schema whose constraints are stricter than the one
/// consumers receive.
/// </para>
/// </remarks>
[Trait("Category", "Integration")]
[Trait("Database", "SqlServer")]
[Trait("Component", "EventStore")]
public sealed class SqlServerEventStoreRefusesPaddedIdentityShould : IAsyncLifetime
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
	/// <c>Msg 1934</c> and silently creates nothing.
	/// </summary>
	/// <remarks>
	/// A driver connection cannot be used as-is to measure this: <c>Microsoft.Data.SqlClient</c> turns
	/// <c>QUOTED_IDENTIFIER</c> ON when it opens, so in-process provisioning never sees the defect and a
	/// test that merely applied the script would have stayed green throughout. The setting is turned back
	/// OFF explicitly here so the arm reproduces the consumer's tool rather than ours.
	/// </remarks>
	[Fact]
	public async Task Apply_TheShippedScript_UnderQuotedIdentifierOff()
	{
		_requiredContainer.Require();

		await using var connection = new SqlConnection(_connectionString);
		await connection.OpenAsync().ConfigureAwait(false);

		await ExecuteAsync(connection, "SET QUOTED_IDENTIFIER OFF;").ConfigureAwait(false);

		// CONTROL on the instrument: with the setting OFF, an indexed computed column MUST still be
		// refused. If this does not raise, the arm below cannot distinguish a script that needs the
		// setting from one that does not, and its pass would mean nothing.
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
			+ "consumer applying it with sqlcmd gets exactly this session, and an indexed computed column "
			+ "would fail with Msg 1934 and leave no table at all.");

		// No computed column survives: the property above is a consequence of this, so pin it directly
		// rather than relying on the table count to keep catching a reintroduction.
		var computed = await ScalarAsync(
			connection,
			"SELECT COUNT(*) FROM sys.computed_columns WHERE object_id = OBJECT_ID(N'dbo.EventStoreEvents');")
			.ConfigureAwait(false);

		computed.ShouldBe(0, "a PERSISTED computed column in this table reintroduces the Msg 1934 refusal.");
	}

	[Theory]
	[InlineData("TenantId")]
	[InlineData("EventId")]
	[InlineData("AggregateId")]
	[InlineData("AggregateType")]
	public async Task Refuse_AnIdentityColumn_CarryingATrailingSpace(string column)
	{
		_requiredContainer.Require();

		await using var connection = await OpenProvisionedAsync().ConfigureAwait(false);

		// CONTROL, asserted first: the unpadded row this arm pads must itself be storable. Without it a
		// rejection below could be any constraint at all -- a NOT NULL, a CHECK on the batch columns --
		// and the arm would pass while measuring nothing about padding.
		var baseline = await Record.ExceptionAsync(
			() => InsertAsync(connection, column, pad: false, version: 1)).ConfigureAwait(false);
		baseline.ShouldBeNull(
			$"the unpadded row must insert, or a rejection of the padded one proves nothing about {column}");

		// THE VERSION DIFFERS, AND THAT IS WHAT MAKES THIS ARM NON-VACUOUS. Measured: with the padded row
		// at the SAME version, it is refused by UQ_EventStoreEvents_Stream rather than by the CHECK --
		// because the pad collapses into the baseline row's value INSIDE the unique key, which is the very
		// defect under test. The arm then passes whether or not the CHECK exists, so deleting the CHECK
		// would not redden it. At a distinct version the row collides with nothing and the CHECK is the
		// only constraint that can refuse it.
		var padded = await Record.ExceptionAsync(
			() => InsertAsync(connection, column, pad: true, version: 2)).ConfigureAwait(false);

		_ = padded.ShouldNotBeNull(
			$"a trailing space on {column} must be unstorable. Stored, it collapses into the unpadded "
			+ "value inside the natural keys, so two distinct identities share one key and the collision "
			+ "is reported as an ordinary concurrency conflict.");
		padded.Message.ShouldContain(
			"Unpadded",
			Case.Insensitive,
			$"expected the CK_EventStoreEvents_*Unpadded constraint to refuse it, got: {padded.Message}");
	}

	/// <summary>
	/// The liveness half: the narrowed keys must still admit every legitimate row. A schema that refused
	/// everything would satisfy all four safety arms above and be useless.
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
			"the narrowed stream key must still refuse a second append at the same version for the same "
			+ "tenant, which is the optimistic-concurrency guarantee itself.");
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
			["EventId"] = $"evt-{position}",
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
