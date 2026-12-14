// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Runtime.CompilerServices;

using Excalibur.Data;
using Excalibur.Dispatch.Integration.Tests.Authorization;
using Excalibur.Testing.Conformance;

using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;

using Npgsql;

if (args.Length != 2 || RuntimeFeature.IsDynamicCodeSupported)
{
	Console.Error.WriteLine("Run the native executable with SQL Server and PostgreSQL connections for exclusively owned test databases.");
	return 2;
}

using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
var token = timeout.Token;
var schema = "agc_" + Guid.NewGuid().ToString("N");
var sqlProvisioned = false;
var postgresProvisioned = false;
var arms = 0;
Exception? failure = null;
try
{
	await ShippedActivityGroupSchema.ProvisionSqlServerAsync(args[0], schema, token);
	sqlProvisioned = true;
	await ShippedActivityGroupSchema.ProvisionPostgresAsync(args[1], schema, token);
	postgresProvisioned = true;
	var kits = new ActivityGroupStoreConformanceTestKit[]
	{
		new InMemoryKit(token), new SqlServerKit(args[0], schema, token), new PostgresKit(args[1], schema, token),
	};
	foreach (var kit in kits)
	{
		await kit.ActivityGroupExistsAsync_ShouldRespectTenantAndName();
		arms++;
		await kit.CreateActivityGroupAsync_DuplicateTripleShouldReturnZero();
		arms++;
	}
}
catch (Exception exception)
{
	failure = exception;
}
finally
{
	if (sqlProvisioned)
	{
		await CleanupAsync(cleanupToken => ShippedActivityGroupSchema.TruncateSqlServerAsync(args[0], schema, cleanupToken));
	}
	if (postgresProvisioned)
	{
		await CleanupAsync(cleanupToken => ShippedActivityGroupSchema.TruncatePostgresAsync(args[1], schema, cleanupToken));
	}
}

if (failure is not null)
{
	Console.Error.WriteLine(failure);
	return 1;
}
Console.WriteLine($"PASS ActivityGroupStore NativeAOT: arms={arms}, dynamicCodeSupported={RuntimeFeature.IsDynamicCodeSupported}");
return 0;

async Task CleanupAsync(Func<CancellationToken, Task> cleanup)
{
	using var cleanupBudget = new CancellationTokenSource(TimeSpan.FromSeconds(30));
	try
	{
		await cleanup(cleanupBudget.Token);
	}
	catch (Exception exception)
	{
		failure = failure is null ? exception : new AggregateException(failure, exception);
	}
}

internal sealed class InMemoryKit(CancellationToken token) : ActivityGroupStoreConformanceTestKit
{
	protected override CancellationToken TestCancellationToken => token;
	protected override void ConfigureProvider(IServiceCollection services) => services.AddExcaliburA3Core();
}

internal sealed class SqlServerKit(string connectionString, string schema, CancellationToken token) : ActivityGroupStoreConformanceTestKit
{
	protected override CancellationToken TestCancellationToken => token;
	protected override void ConfigureProvider(IServiceCollection services)
	{
		services.AddScoped<IDomainDb>(_ => new DomainDb(new SqlConnection(connectionString)));
		services.AddExcaliburA3Core().UseSqlServer(options => options.SchemaName = schema);
	}
}

internal sealed class PostgresKit(string connectionString, string schema, CancellationToken token) : ActivityGroupStoreConformanceTestKit
{
	protected override CancellationToken TestCancellationToken => token;
	protected override void ConfigureProvider(IServiceCollection services)
	{
		services.AddScoped<IDomainDb>(_ => new DomainDb(new NpgsqlConnection(connectionString)));
		services.AddExcaliburA3Core().UsePostgres(options => options.SchemaName = schema);
	}
}
