// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Outbox.DependencyInjection;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Excalibur.Outbox.Tests.DependencyInjection;

/// <summary>
/// The check reaches the configured store through the real container. Every arm resolves from a built
/// provider: a registration test answers "is it registered", and this owes "does the probe the host will
/// take actually come back from the store the host will use".
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Outbox")]
public sealed class OutboxSchemaValidationWiringShould
{
	private const string ConnectionString = "Server=localhost;Database=TestDb;User Id=test;Password=test;Encrypt=False;";

	[Fact]
	public void Reach_the_sqlserver_outbox_probe_through_the_real_container()
	{
		using var provider = BuildProvider();

		var probe = Resolve(provider);

		probe.ShouldNotBeNull();
		probe.SchemaRequirement.Table.ShouldBe("[dbo].[OutboxMessages]");
		probe.SchemaRequirement.Columns.ShouldContain("TenantId");
		probe.SchemaRequirement.Columns.ShouldContain("Status");
	}

	[Fact]
	public void Register_the_hosted_service_once_however_often_it_is_called()
	{
		var services = Configure();
		_ = services.AddOutboxSchemaValidation();
		_ = services.AddOutboxSchemaValidation();

		using var provider = services.BuildServiceProvider();

		provider.GetServices<IHostedService>()
			.Count(static hosted => hosted is OutboxSchemaValidationHostedService)
			.ShouldBe(1);
	}

	[Fact]
	public void Change_nothing_for_a_host_that_does_not_opt_in()
	{
		using var provider = Configure().BuildServiceProvider();

		provider.GetService<OutboxSchemaProbeSource>().ShouldBeNull();
		provider.GetServices<IHostedService>()
			.ShouldNotContain(static hosted => hosted is OutboxSchemaValidationHostedService);
	}

	private static ServiceCollection Configure()
	{
		var services = new ServiceCollection();
		services.AddLogging();
		_ = services.AddSqlServerOutboxStore(options => options.ConnectionString = ConnectionString);
		return services;
	}

	private static ServiceProvider BuildProvider()
	{
		var services = Configure();
		_ = services.AddOutboxSchemaValidation();
		return services.BuildServiceProvider();
	}

	private static IOutboxSchemaProbe? Resolve(IServiceProvider provider) =>
		provider.GetRequiredService<OutboxSchemaProbeSource>().Resolve(provider);
}
