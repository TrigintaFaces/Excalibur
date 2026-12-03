// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.EventSourcing.Migration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Excalibur.EventSourcing.Tests.Core.Migration;

[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
[Trait("Pattern", "Regression")]
public sealed class MigrationConfigurationBindingShould
{
    [Fact]
    public void BindScalarsPreserveCodeConfigurationAndNotifyOnReload()
    {
        using var configuration = new ConfigurationManager();
        configuration["DryRun"] = "true";
        configuration["ContinueOnError"] = "true";
        configuration["ParallelStreams"] = "4";
        configuration["MaxEvents"] = "7";
        var services = new ServiceCollection();
        services.AddEventSourcingMigration(o =>
        {
            o.BatchSize = 123;
            o.Plans.Add(new MigrationPlan("Order", "a", "b"));
        });
        services.AddEventSourcingMigration(configuration);
        using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<MigrationRunnerOptions>>();
        var options = monitor.CurrentValue;
        options.DryRun.ShouldBeTrue();
        options.ContinueOnError.ShouldBeTrue();
        options.ParallelStreams.ShouldBe(4);
        options.BatchSize.ShouldBe(123);
        options.Plans.ShouldHaveSingleItem().TargetAggregateId.ShouldBe("b");
        options.MaxEvents.ShouldBe(7);
        var notifications = 0;
        using var subscription = monitor.OnChange((_, _) => notifications++);
        configuration["BatchSize"] = "234";
        ((IConfigurationRoot)configuration).Reload();
        monitor.CurrentValue.BatchSize.ShouldBe(234);
        notifications.ShouldBeGreaterThan(0);
    }

    [Theory]
    [InlineData("ParallelStreams", "not-a-number", "Failed to convert")]
    [InlineData("DryRun", "", "must not be empty")]
    [InlineData("MaxEvents", "", "must not be empty")]
    public void RejectUnusableConfiguration(string key, string value, string guidance)
    {
        using var configuration = new ConfigurationManager();
        configuration[key] = value;
        var services = new ServiceCollection();
        services.AddEventSourcingMigration(configuration);
        using var provider = services.BuildServiceProvider();
        var error = Should.Throw<InvalidOperationException>(() =>
            provider.GetRequiredService<IOptions<MigrationRunnerOptions>>().Value);
        error.Message.ShouldContain(guidance);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task ValidateConfigurationAtHostStartup(int parallelStreams)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration["ParallelStreams"] = parallelStreams.ToString(System.Globalization.CultureInfo.InvariantCulture);
        builder.Services.AddEventSourcingMigration(builder.Configuration);
        using var host = builder.Build();
        if (parallelStreams == 0)
        {
            await Should.ThrowAsync<OptionsValidationException>(() => host.StartAsync());
        }
        else
        {
            await host.StartAsync();
            await host.StopAsync();
        }
    }
}
