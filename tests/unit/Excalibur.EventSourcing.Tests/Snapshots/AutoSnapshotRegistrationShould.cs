// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Excalibur.Dispatch;
using Excalibur.Domain.Model;

namespace Excalibur.EventSourcing.Tests.Snapshots;

[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
[Trait("Pattern", "Regression")]
public sealed class AutoSnapshotRegistrationShould
{
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public void ComposeGlobalDefaultsAndNamedOverrides(bool globalConfiguration, bool namedConfiguration, bool namedFirst)
    {
        var services = new ServiceCollection();
        using var global = Config("EventCountThreshold", "10", "VersionThreshold", "100");
        using var named = Config("EventCountThreshold", "2");
        services.AddExcalibur(x => x.AddEventSourcing(es =>
        {
            void RegisterGlobal()
            {
                if (globalConfiguration) { es.UseAutoSnapshots(global); }
                else { es.UseAutoSnapshots(o => { o.EventCountThreshold = 10; o.VersionThreshold = 100; }); }
            }
            void RegisterNamed()
            {
                if (namedConfiguration) { es.UseAutoSnapshots<Order>(named); }
                else { es.UseAutoSnapshots<Order>(o => o.EventCountThreshold = 2); }
            }
            if (namedFirst) { RegisterNamed(); RegisterGlobal(); }
            else { RegisterGlobal(); RegisterNamed(); }
        }));
        using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<AutoSnapshotOptions>>();
        monitor.Get(nameof(Order)).EventCountThreshold.ShouldBe(2);
        monitor.Get(nameof(Order)).VersionThreshold.ShouldBe(100);
        monitor.Get("AnotherAggregate").EventCountThreshold.ShouldBe(10);
        monitor.Get("AnotherAggregate").VersionThreshold.ShouldBe(100);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(false, 2)]
    [InlineData(true, 2)]
    public async Task ValidateNamedOnlySettingsAtStartup(bool configuration, int threshold)
    {
        var builder = Host.CreateApplicationBuilder();
        using var settings = Config("EventCountThreshold", threshold.ToString(System.Globalization.CultureInfo.InvariantCulture));
        builder.Services.AddExcalibur(x => x.AddEventSourcing(es =>
        {
            es.UseInMemory();
            es.RegisterEventTypes<RegisteredEvent>();
            if (configuration) { es.UseAutoSnapshots<Order>(settings); }
            else { es.UseAutoSnapshots<Order>(o => o.EventCountThreshold = threshold); }
        }));
        using var host = builder.Build();
        if (threshold == 0)
        {
            var error = await Should.ThrowAsync<OptionsValidationException>(() => host.StartAsync());
            error.OptionsName.ShouldBe(nameof(Order));
            error.Failures.ShouldContain(f => f.Contains("EventCountThreshold", StringComparison.Ordinal));
        }
        else
        {
            await host.StartAsync();
            await host.StopAsync();
        }
    }

    [Fact]
    public void RefreshPreviouslyCachedAggregateNamesFromMultipleGlobalSections()
    {
        using var counts = Config("EventCountThreshold", "10");
        using var versions = Config("VersionThreshold", "100");
        using var named = Config("EventCountThreshold", "2");
        var services = new ServiceCollection();
        services.AddExcalibur(x => x.AddEventSourcing(es =>
        {
            es.UseAutoSnapshots(counts);
            es.UseAutoSnapshots(versions);
            es.UseAutoSnapshots<Order>(named);
        }));
        using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<AutoSnapshotOptions>>();
        monitor.Get("UnregisteredAggregate").EventCountThreshold.ShouldBe(10);
        monitor.Get(nameof(Order)).EventCountThreshold.ShouldBe(2);
        var notifications = new List<string?>();
        using var subscription = monitor.OnChange((_, name) => notifications.Add(name));
        counts["EventCountThreshold"] = "20";
        counts.Reload();
        notifications.ShouldContain(string.Empty);
        monitor.Get("UnregisteredAggregate").EventCountThreshold.ShouldBe(20);
        monitor.Get(nameof(Order)).EventCountThreshold.ShouldBe(2);
        versions["VersionThreshold"] = "200";
        versions.Reload();
        monitor.Get("UnregisteredAggregate").VersionThreshold.ShouldBe(200);
        monitor.Get(nameof(Order)).VersionThreshold.ShouldBe(200);
        named["EventCountThreshold"] = "3";
        named.Reload();
        monitor.Get(nameof(Order)).EventCountThreshold.ShouldBe(3);
        notifications.ShouldContain(nameof(Order));
    }

    [Fact]
    public void RecoverFromInvalidGlobalReloadAndReleaseSubscriptionsWithProvider()
    {
        using var settings = Config("EventCountThreshold", "10");
        var cache = new CountingCache();
        var services = new ServiceCollection();
        services.AddSingleton<IOptionsMonitorCache<AutoSnapshotOptions>>(cache);
        services.AddExcalibur(x => x.AddEventSourcing(es => es.UseAutoSnapshots(settings)));
        using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<AutoSnapshotOptions>>();
        monitor.Get("ArbitraryAggregate").EventCountThreshold.ShouldBe(10);
        var notifications = 0;
        using var subscription = monitor.OnChange((_, _) => notifications++);
        settings["EventCountThreshold"] = "0";
        Should.Throw<AggregateException>(() => settings.Reload());
        Should.Throw<OptionsValidationException>(() => monitor.Get("ArbitraryAggregate"));
        settings["EventCountThreshold"] = "30";
        settings.Reload();
        monitor.Get("ArbitraryAggregate").EventCountThreshold.ShouldBe(30);
        notifications.ShouldBeGreaterThan(0);
        provider.Dispose();
        var clears = cache.Clears;
        var delivered = notifications;
        settings["EventCountThreshold"] = "40";
        settings.Reload();
        cache.Clears.ShouldBe(clears);
        notifications.ShouldBe(delivered);
    }

    [Fact]
    public void AllowNamedOverrideToExplicitlyDisableGlobalThreshold()
    {
        var services = new ServiceCollection();
        services.AddExcalibur(x => x.AddEventSourcing(es =>
        {
            es.UseAutoSnapshots<Order>(o => o.EventCountThreshold = null);
            es.UseAutoSnapshots(o => o.EventCountThreshold = 10);
        }));
        using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<AutoSnapshotOptions>>();
        monitor.Get(nameof(Order)).EventCountThreshold.ShouldBeNull();
        monitor.Get("AnotherAggregate").EventCountThreshold.ShouldBe(10);
    }

    private static ConfigurationRoot Config(params string[] entries)
    {
        var values = new Dictionary<string, string?>();
        for (var i = 0; i < entries.Length; i += 2) { values.Add(entries[i], entries[i + 1]); }
        return (ConfigurationRoot)new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    // Declares the category explicitly, because the options these arms compose are KEYED by it and the
    // repository looks them up under the same name. The fixture previously declared nothing and the
    // registration fell back to the CLR name -- which keyed the options under "Order" while an aggregate
    // declaring any other name read them under that other name, so every setting here was silently
    // unreachable for the one configuration that matters. The fallback is gone; the name is declared.
    [StreamName("Order")]
    private sealed class Order;

    private sealed class CountingCache : IOptionsMonitorCache<AutoSnapshotOptions>
    {
        private readonly OptionsCache<AutoSnapshotOptions> _inner = new();
        internal int Clears { get; private set; }
        public AutoSnapshotOptions GetOrAdd(string? name, Func<AutoSnapshotOptions> createOptions) => _inner.GetOrAdd(name, createOptions);
        public bool TryAdd(string? name, AutoSnapshotOptions options) => _inner.TryAdd(name, options);
        public bool TryRemove(string? name) => _inner.TryRemove(name);
        public void Clear() { Clears++; _inner.Clear(); }
    }

    [MessageName("SnapshotRegistration.RegisteredEvent")]
    private sealed record RegisteredEvent : DomainEvent;
}
