// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Data;
using Excalibur.Testing.Conformance;

using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;

using Npgsql;

namespace Excalibur.Dispatch.Integration.Tests.Authorization;

[Collection(ContainerCollections.SqlServer)]
[Trait("Category", "Integration")]
[Trait("Component", "A3")]
[Trait("Pattern", "Store")]
public sealed class SqlServerActivityGroupStoreConformanceShould(SqlServerFixture fixture)
	: ActivityGroupStoreConformanceTestKit, IAsyncLifetime
{
	private readonly string _schema = "agc_" + Guid.NewGuid().ToString("N");
	protected override CancellationToken TestCancellationToken => TestContext.Current.CancellationToken;

	public async ValueTask InitializeAsync() =>
		await ShippedActivityGroupSchema.ProvisionSqlServerAsync(fixture.ConnectionString, _schema, TestCancellationToken);

	public async ValueTask DisposeAsync() =>
		await ShippedActivityGroupSchema.TruncateSqlServerAsync(fixture.ConnectionString, _schema, CancellationToken.None);

	protected override void ConfigureProvider(IServiceCollection services)
	{
		services.AddScoped<IDomainDb>(_ => new DomainDb(new SqlConnection(fixture.ConnectionString)));
		services.AddExcaliburA3Core().UseSqlServer(options => options.SchemaName = _schema);
	}

	[Fact]
	public override Task ActivityGroupExistsAsync_ShouldRespectTenantAndName() => base.ActivityGroupExistsAsync_ShouldRespectTenantAndName();
	[Fact]
	public override Task CreateActivityGroupAsync_DuplicateTripleShouldReturnZero() => base.CreateActivityGroupAsync_DuplicateTripleShouldReturnZero();
	[Fact]
	public override Task ConformanceSuite_ShouldWireEveryArm() => base.ConformanceSuite_ShouldWireEveryArm();
}

[Collection(ContainerCollections.Postgres)]
[Trait("Category", "Integration")]
[Trait("Component", "A3")]
[Trait("Pattern", "Store")]
public sealed class PostgresActivityGroupStoreConformanceShould(PostgresFixture fixture)
	: ActivityGroupStoreConformanceTestKit, IAsyncLifetime
{
	private readonly string _schema = "agc_" + Guid.NewGuid().ToString("N");
	protected override CancellationToken TestCancellationToken => TestContext.Current.CancellationToken;

	public async ValueTask InitializeAsync() =>
		await ShippedActivityGroupSchema.ProvisionPostgresAsync(fixture.ConnectionString, _schema, TestCancellationToken);

	public async ValueTask DisposeAsync() =>
		await ShippedActivityGroupSchema.TruncatePostgresAsync(fixture.ConnectionString, _schema, CancellationToken.None);

	protected override void ConfigureProvider(IServiceCollection services)
	{
		services.AddScoped<IDomainDb>(_ => new DomainDb(new NpgsqlConnection(fixture.ConnectionString)));
		services.AddExcaliburA3Core().UsePostgres(options => options.SchemaName = _schema);
	}

	[Fact]
	public override Task ActivityGroupExistsAsync_ShouldRespectTenantAndName() => base.ActivityGroupExistsAsync_ShouldRespectTenantAndName();
	[Fact]
	public override Task CreateActivityGroupAsync_DuplicateTripleShouldReturnZero() => base.CreateActivityGroupAsync_DuplicateTripleShouldReturnZero();
	[Fact]
	public override Task ConformanceSuite_ShouldWireEveryArm() => base.ConformanceSuite_ShouldWireEveryArm();
}
