// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Dapper;

using Excalibur.Compliance;
using Excalibur.Compliance.Postgres.Erasure;

using Npgsql;

namespace Excalibur.Dispatch.Integration.Tests.Compliance.Postgres;

/// <summary>
/// The configured destruction-intents table name decides which table the PostgreSQL erasure store
/// provisions, on a real server. The store reaches the option through a composed, schema-qualified name,
/// so the option has no call site of its own to observe; this is the observation.
/// </summary>
[IntegrationTest]
[Collection(ContainerCollections.Postgres)]
[Trait(TraitNames.Category, TestCategories.Integration)]
[Trait(TraitNames.Component, TestComponents.Compliance)]
[Trait("Infrastructure", TestInfrastructure.Postgres)]
public sealed class PostgresErasureIntentsTableNameShould(PostgresFixture fixture) : IntegrationTestBase
{
	private const string DefaultName = "erasure_destruction_intents";

	/// <summary>The shipped default is unchanged.</summary>
	[Fact]
	public async Task Provision_the_intents_table_under_its_default_name()
	{
		var schema = "intents_default_" + Guid.NewGuid().ToString("N")[..12];

		var tables = await TablesProvisionedAsync(schema, configure: null);

		tables.ShouldContain(DefaultName);
	}

	/// <summary>A configured name is the table that exists, and nothing is provisioned under the default.</summary>
	[Fact]
	public async Task Provision_the_intents_table_under_the_configured_name()
	{
		var schema = "intents_named_" + Guid.NewGuid().ToString("N")[..12];

		var tables = await TablesProvisionedAsync(schema, o => o.DestructionIntentsTableName = "staged_intents");

		tables.ShouldContain("staged_intents");
		tables.ShouldNotContain(DefaultName);
	}

	private async Task<List<string>> TablesProvisionedAsync(string schema, Action<PostgresErasureStoreOptions>? configure)
	{
		var options = new PostgresErasureStoreOptions
		{
			ConnectionString = fixture.ConnectionString,
			SchemaName = schema,
			AutoCreateSchema = true,
		};
		configure?.Invoke(options);
		using (var store = new PostgresErasureStore(
			Microsoft.Extensions.Options.Options.Create(options),
			ConformanceDataSubjectHasher.Instance,
			EnabledTestLogger.Create<PostgresErasureStore>(),
			UntenantedContext.Instance,
			Microsoft.Extensions.Options.Options.Create(new TenantContextOptions { RequireTenant = false })))
		{
			// Any call provisions the schema; the answer itself is not the subject.
			_ = await store.GetStatusAsync(Guid.NewGuid(), TestCancellationToken);
		}

		// Read the server's own catalogue on an independent connection, not through the store under test.
		await using var connection = new NpgsqlConnection(fixture.ConnectionString);
		var names = await connection.QueryAsync<string>(new CommandDefinition(
			"SELECT table_name FROM information_schema.tables WHERE table_schema = @schema",
			new { schema },
			cancellationToken: TestCancellationToken));
		return [.. names];
	}
}
