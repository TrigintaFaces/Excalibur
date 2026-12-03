// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Compliance;
using Excalibur.Dispatch;
using Excalibur.EventSourcing.DependencyInjection;
using Excalibur.EventSourcing.Erasure;
using Excalibur.EventSourcing.TieredStorage;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

using IEventStore = Excalibur.EventSourcing.IEventStore;
using System.Linq;

namespace Excalibur.EventSourcing.Tests.TieredStorage;

/// <summary>
/// Author≠implementer lock for the erasure-capability startup gate. The tiered decorator deliberately
/// refuses the <see cref="IEventStoreErasure"/> probe — it can erase the hot tier only, and the archived
/// range has no erase surface — so a host that composes cold-tier archival with event-store erasure has a
/// composition that can never honour a right-to-erasure request. That must be reported at host startup,
/// while the consumer can still change the composition, not at the first erasure request when a statutory
/// clock is already running.
/// </summary>
/// <remarks>
/// <para>
/// <b>SAFETY:</b> tiered storage + <c>UseEventStoreErasure</c> fails at startup validation
/// (<c>ValidateOnStart</c> → <see cref="OptionsValidationException"/>). <see cref="IStartupValidator"/> is
/// the host-free stand-in for host start — <c>IHost.StartAsync</c> runs this same validator.
/// </para>
/// <para>
/// <b>LIVENESS:</b> erasure WITHOUT tiered storage starts clean and the contributor still resolves.
/// Without this arm a guard that failed unconditionally would look green.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
[Trait("Feature", "TieredStorage")]
public sealed class TieredErasureGuardShould
{
    [Fact]
    public void FailAtHostStartup_WhenTieredStorageIsCombinedWithErasure()
    {
        var services = new ServiceCollection();
        _ = services.AddLogging();
        _ = services.AddSingleton(A.Fake<IColdEventStore>());
        // The inner store supports both erasure and fresh observations. The rejection must come
        // from tiering's inability to erase cold data, not an unrelated missing reader capability.
        var hot = A.Fake<IEventStore>(o => o.Implements<IEventStoreErasure>());
        A.CallTo(() => hot.GetService(typeof(IEventStoreErasure))).Returns((IEventStoreErasure)hot);
        A.CallTo(() => hot.GetService(typeof(IEventStoreAuthoritativeReader))).Returns(new TestEventStateReader(hot));
        _ = services.AddExcaliburEventSourcing(b =>
        {
            _ = b.UseInMemory();
            services.AddKeyedSingleton<IEventStore>("default", hot);
            _ = b.UseEventStoreErasure<SubjectHashIsAggregateIdMapping>();
            _ = b.UseTieredStorage(policy => policy.MaxAge = TimeSpan.FromDays(90));
        });

        using var provider = services.BuildServiceProvider();
        var validator = provider.GetRequiredService<IStartupValidator>();

        var thrown = Should.Throw<OptionsValidationException>(
            validator.Validate,
            "the tiered decorator cannot erase the archived range, so the composition must be rejected at host startup — not at the first right-to-erasure request.");

        thrown.Message.ShouldContain(
            nameof(TieredEventStoreDecorator),
            Case.Sensitive,
            "the failure must name the composed store the consumer has to change.");
    }

    [Fact]
    public void StartCleanly_WhenErasureWithoutTieredStorage()
    {
        var services = new ServiceCollection();
        _ = services.AddLogging();
        _ = services.AddExcaliburEventSourcing(b =>
        {
            _ = b.UseInMemory();
            _ = b.UseEventStoreErasure<SubjectHashIsAggregateIdMapping>();
        });

        using var provider = services.BuildServiceProvider();

        Should.NotThrow(
            provider.GetRequiredService<IStartupValidator>().Validate,
            "an erasure host with no cold tier composes a store that answers the erasure probe, so the gate must stay silent.");
        // By NAME, and the distinction is the whole assertion. Erasure wiring registers more than one
        // IErasureContributor, and GetRequiredService returns only the LAST -- the projection-gap
        // reporter, whose factory is a plain constructor call that cannot throw. Resolving that one
        // proves nothing about the probe: this arm exists to force the EVENT-STORE contributor's
        // factory to run, because that factory is the thing that throws when the composed store does
        // not answer the erasure probe. Written the other way the assertion could not fail.
        provider.GetServices<IErasureContributor>()
            .Single(c => c.Name == "EventStore")
            .ShouldNotBeNull(
                "the event-store contributor's factory probes the composed store and throws when it "
                + "cannot erase, so resolving it is what proves a no-cold-tier host composes cleanly.");
    }

    [Fact]
    public void ReportTheShardingRefusal_NotAResolutionError_WhenShardingIsCombinedWithErasure()
    {
        // The routing store needs a per-tenant resolver this composition never registers. Probing it at
        // boot used to throw that resolution error out of StartupValidator, ahead of the sharding gate's
        // refusal, so the consumer was told about a missing resolver instead of the unsupported pairing.
        var services = new ServiceCollection();
        _ = services.AddLogging();
        _ = services.AddExcaliburEventSourcing(b =>
        {
            _ = b.UseInMemory();
            _ = b.UseEventStoreErasure<SubjectHashIsAggregateIdMapping>();
            _ = b.EnableTenantSharding(o => o.DefaultShardId = "shard-default");
        });

        using var provider = services.BuildServiceProvider();

        var thrown = Should.Throw<OptionsValidationException>(
            provider.GetRequiredService<IStartupValidator>().Validate,
            "erasure together with sharding must be refused at startup by the gate that owns it.");
        thrown.Message.ShouldContain("tenant-sharding", Case.Sensitive);
        thrown.Message.ShouldNotContain("Cold-tier", Case.Sensitive);
    }

    private sealed class SubjectHashIsAggregateIdMapping : IAggregateDataSubjectMapping
    {
        public Task<IReadOnlyList<AggregateReference>> GetAggregatesForDataSubjectAsync(
            string dataSubjectIdHash,
            string? tenantId,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<AggregateReference>>(
                [new AggregateReference(dataSubjectIdHash, "Order")]);
    }
}
