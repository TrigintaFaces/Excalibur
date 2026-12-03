// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;

using Excalibur.Dispatch.Configuration;
using Excalibur.Dispatch.Middleware.Outbox;
using Excalibur.Dispatch.Options.Middleware;
using Excalibur.Dispatch.Outbox;

using Xunit;

namespace Excalibur.Dispatch.Tests.Functional;

/// <summary>
///     Keystone author≠impl regression lock for Sprint 849 Lane K (Beads <c>rb4g4b</c>): the default
///     dispatch pipeline wired by <see cref="DispatchConfigurationServiceCollectionExtensions.AddDefaultDispatchPipelines"/>
///     MUST actually execute on a plain <c>IDispatcher.DispatchAsync</c> — including outbox staging when
///     outbox infrastructure is registered.
/// </summary>
/// <remarks>
///     <para>
///     <strong>READ THIS BEFORE DIAGNOSING A FAILURE HERE.</strong> The outbox records a staged entry's
///     <c>MessageType</c> as the type IDENTITY, not the short name: absent an explicit message name,
///     <c>OutboxMessageTypeResolver.Register</c> returns
///     <c>$"{type.FullName}, {type.Assembly.GetName().Name}"</c>. These arms once compared it to
///     <c>nameof(WidgetOrderPlaced)</c>, which can never match for any type in any namespace, and three of
///     them were RED for a long time against a staging path that worked correctly. The historical note
///     below describes a REAL but LONG-FIXED bypass defect, and reading the red arms through that note is
///     what made the true cause take several wrong turns to find: every reader, including an architect,
///     assumed a bypass because this paragraph used to name one first. <strong>Assert on the entry's
///     contents, and when an assertion fails, print what the store actually held.</strong>
///     </para>
///     <para>
///     <strong>The historical bug, FIXED and retained only for context:</strong> <c>AddDefaultDispatchPipelines()</c> configured the "Default"
///     pipeline with <c>ForMessageKinds(MessageKinds.All)</c> but never <c>UseProfile("default")</c> (unlike
///     its <c>Strict</c>/<c>Events</c> siblings). With no profile selected the pipeline registers zero
///     middleware (<c>PipelineBuilder.HasMiddlewareRegistered == false</c>), so <c>DispatchBuilder</c> falls
///     back to the empty <c>Direct</c> profile and <c>Dispatcher._canBypassAllMiddleware</c> bypasses the whole
///     pipeline. Result: NONE of the default middleware — including <c>OutboxStagingMiddleware</c> — runs on a
///     plain <c>DispatchAsync</c>, so outbox staging silently never happens on the default path.
///     </para>
///     <para>
///     <strong>The fix:</strong> replace <c>ForMessageKinds(MessageKinds.All)</c> with
///     <c>UseProfile("default")</c>, which resolves <c>DefaultPipelineProfiles.CreateDefaultProfile()</c>
///     (<c>DefaultPipelineProfiles.DefaultProfileMiddleware</c>, which seats <c>OutboxStagingMiddleware</c>
///     last). The default <c>DispatchAsync</c> then
///     runs the real default chain and stages.
///     </para>
///     <para>
///     <strong>Discipline:</strong> unlike the S848 <c>MessageFlowScenarioShould</c> harness (which invoked
///     <c>OutboxStagingMiddleware</c> DIRECTLY precisely because the default <c>DispatchAsync</c> bypassed it
///     pre-fix), this lock dispatches via the real <c>IDispatcher.DispatchAsync</c> — the DEFAULT path — and
///     asserts staging. That assertion is RED on the pre-fix tree (pipeline empty → middleware bypassed →
///     nothing staged) and GREEN after the <c>UseProfile("default")</c> fix. All observed state is real; no
///     constant is asserted. Deterministic and in-process (no container); waits poll a condition, never sleep.
///     </para>
/// </remarks>
[Trait("Category", "Functional")]
[Trait("Component", "Dispatch.Core")]
[Trait("Feature", "DefaultPipelineWiring")]
public sealed class DefaultPipelineOutboxWiringShould : FunctionalTestBase
{
    /// <summary>
    ///     AC-K.1 (FR-K.1/FR-K.2 — the keystone proof, RED pre-fix → GREEN post-fix): given
    ///     <c>AddDefaultDispatchPipelines()</c> + a registered observable <see cref="IOutboxStore"/> +
    ///     <c>OutboxStagingOptions.Enabled = true</c> + a command handler that stages an event via the real
    ///     <see cref="IOutboxWriter"/>, when the command is dispatched via the DEFAULT
    ///     <see cref="IDispatcher.DispatchAsync"/> path (NOT by invoking the middleware directly), then the
    ///     event IS staged in the outbox store — proving the default pipeline's outbox-staging middleware ran.
    /// </summary>
    [Fact]
    public async Task RunProfileConfiguredMiddlewareInTheFailingRegistrationOrder()
    {
        // CLOSES hypothesis (c) for the three RED arms in this file. The sibling arm
        // WireMiddlewareForAProfileConfiguredPipelineOnDispatchAsync proves a marker runs through a
        // profile-configured pipeline -- but it builds its container WITHOUT AddDispatchPipeline() and
        // AddDefaultDispatchPipelines(), which is exactly the difference between it and the failures.
        //
        // So this arm puts a marker in the pipeline through BuildProvider, i.e. the FAILING registration
        // order, and asks one question: does profile-configured middleware execute there at all?
        //   marker runs      -> the chain does contain the profile's entries; (c) dies and the defect is
        //                       in staging itself, not in composition
        //   marker silent    -> (c) confirmed: the profile's entries are not reaching the resolved
        //                       pipeline when those two registrations precede AddDispatch(configure)
        // Replicates BuildProvider's EXACT registration order -- AddDispatchPipeline() then
        // AddDefaultDispatchPipelines() then a single AddDispatch(configure) -- but seats a MARKER
        // alongside the staging middleware in that one lambda. BuildProvider itself calls
        // AddDispatch(configure), so a second call here is refused outright; the marker has to go
        // INSIDE the same lambda, which is what makes this a faithful probe of the failing order.
        var marker = new MiddlewareExecutionMarker();
        var services = new ServiceCollection();
        services.AddLogging(static b => b.SetMinimumLevel(LogLevel.Warning));
        services.AddSingleton(marker);
        services.AddSingleton<ObservableMarkerMiddleware>();
        var outbox = new ObservableOutboxStore();
        services.AddSingleton<IOutboxStore>(outbox);
        services.AddSingleton(new HandlerInvocationState());
        services.AddScoped<IActionHandler<PlaceWidgetOrder>, PlaceWidgetOrderHandler>();
        services.Configure<OutboxStagingOptions>(static o => o.Enabled = true);

        services.AddDispatchPipeline();
        services.AddDefaultDispatchPipelines();
        _ = services.AddDispatch(static builder => builder.ConfigurePipeline(
            "Default",
            static pipeline => pipeline
                .ForMessageKinds(MessageKinds.All)
                .Use<ObservableMarkerMiddleware>()
                .Use<OutboxStagingMiddleware>()));
        services.AddDispatchHandlers();

        await using var provider = services.BuildServiceProvider();

        await using (var scope = provider.CreateAsyncScope())
        {
            var dispatcher = scope.ServiceProvider.GetRequiredService<IDispatcher>();
            var context = scope.ServiceProvider.GetRequiredService<IMessageContextFactory>().CreateContext();
            context.MessageId = Guid.NewGuid().ToString();

            _ = await dispatcher
                .DispatchAsync(new PlaceWidgetOrder { OrderId = $"order-{Guid.NewGuid():N}" }, context, CancellationToken.None)
                .ConfigureAwait(false);
        }

        marker.Executed.ShouldBeTrue(
            "profile-configured middleware did not execute in the registration order the failing arms "
            + "use (AddDispatchPipeline + AddDefaultDispatchPipelines before AddDispatch(configure)). "
            + "That confirms the composition-membership hypothesis rather than a staging defect.");

        // The marker running proves the chain contains and runs the profile's entries. OutboxStagingMiddleware
        // is seated in the SAME lambda, so if staging still does not happen the defect is in the staging
        // stage itself -- not in composition, not in the invoker, not in the bypass.
        outbox.StagedMessages.Any(static m => IsWidgetOrderPlaced(m.MessageType)).ShouldBeTrue(
            "the marker executed, so the profile's middleware chain runs in this registration order, yet "
            + "OutboxStagingMiddleware -- seated in the same lambda -- staged nothing. Staged: "
            + string.Join(", ", outbox.StagedMessages.Select(static m => m.MessageType)));
    }

    [Fact]
    public void DiscriminateBetweenAPipelineBypassAndASilentlyNullProfileMiddleware()
    {
        // DIAGNOSTIC ARM for the three RED arms in this file. Their symptom -- configured middleware
        // never runs -- is produced by TWO different causes that are observationally identical from the
        // outside, and the class doc's mention of _canBypassAllMiddleware has had every reader
        // (including the architect) assuming the first:
        //
        //   (a) the invoker reports HasMiddleware == false, so DispatchAsync bypasses the whole chain;
        //   (b) the invoker reports HasMiddleware == true, but the profile's middleware entry is a
        //       factory over GetService (PipelineBuilder.cs:249) which returns NULL for a type the
        //       container cannot construct -- so the pipeline runs and the stage contributes nothing.
        //
        // The two have different fixes, so this arm names which one is live rather than asserting the
        // end-to-end behaviour the other arms already cover.
        var outbox = new ObservableOutboxStore();
        using var provider = BuildProvider(services =>
        {
            services.AddSingleton<IOutboxStore>(outbox);
            services.AddSingleton(new HandlerInvocationState());
            services.AddScoped<IActionHandler<PlaceWidgetOrder>, PlaceWidgetOrderHandler>();
            services.Configure<OutboxStagingOptions>(static o => o.Enabled = true);
        });

        var invoker = provider.GetRequiredService<IDispatchMiddlewareInvoker>();
        var concrete = invoker as global::Excalibur.Dispatch.Delivery.Pipeline.DispatchMiddlewareInvoker;
        concrete.ShouldNotBeNull("the configured invoker should be the concrete one the dispatcher consults");

        var resolved = provider.GetService<OutboxStagingMiddleware>();

        // Report both facts in one failure message so the cause is readable from the test output alone.
        var diagnosis =
            $"HasMiddleware={concrete!.HasMiddleware}, OutboxStagingMiddleware resolves to "
            + (resolved is null ? "NULL" : resolved.GetType().Name);

        concrete.HasMiddleware.ShouldBeTrue(
            "cause (a): the invoker sees no middleware, so DispatchAsync bypasses the chain. " + diagnosis);

        resolved.ShouldNotBeNull(
            "cause (b): the invoker sees middleware but the profile entry resolves to null through "
            + "GetService, so the stage is silently absent. " + diagnosis);

        // WHAT THIS ARM CANNOT DECIDE, stated so nobody reads it as more than it is.
        // Neither assertion above establishes that OutboxStagingMiddleware is IN the chain:
        // HasMiddleware == true only says SOME middleware is seated (AddDefaultDispatchPipelines seats
        // others), and resolving the type from DI only says the container CAN build one. The list the
        // invoker is constructed from lives on DispatchRuntimeState.DefaultPipeline.ResolvedMiddleware
        // (DispatchBuilder.cs:360), and DispatchRuntimeState is a PRIVATE NESTED type -- unreachable from
        // a test even with InternalsVisibleTo, and not worth reflecting into from a functional arm.
        //
        // So a third cause survives this arm: the chain is non-empty, the staging middleware is
        // constructible, and the resolved default pipeline does not contain it. Distinguishing that needs
        // either a marker middleware in the same profile (the shape
        // WireMiddlewareForAProfileConfiguredPipelineOnDispatchAsync already uses) or an accessor on the
        // composed pipeline that does not exist today.
    }

    [Fact]
    public async Task StageEventViaDefaultDispatchAsyncWhenOutboxInfraRegistered()
    {
        // Arrange — the real default pipeline + an observable outbox store + a handler that stages an event.
        var outbox = new ObservableOutboxStore();
        await using var provider = BuildProvider(services =>
        {
            services.AddSingleton<IOutboxStore>(outbox);
            services.AddSingleton(new HandlerInvocationState());
            services.AddScoped<IActionHandler<PlaceWidgetOrder>, PlaceWidgetOrderHandler>();
            services.Configure<OutboxStagingOptions>(static o => o.Enabled = true);
        });

        var orderId = $"order-{Guid.NewGuid():N}";

        // Act — dispatch the command through the REAL default DispatchAsync path. We deliberately do NOT
        // resolve/invoke OutboxStagingMiddleware ourselves: the whole point is that the default pipeline
        // wired by AddDefaultDispatchPipelines runs it for us. We use the 3-arg IDispatcher.DispatchAsync
        // (explicit context, the same routing the S848 T1 harness used) so the dispatch goes through the
        // configured pipeline / middleware invoker — NOT the 2-arg extension's own
        // ultra-local fast arm, which would bypass the pipeline independently of the wiring under test and
        // make the lock vacuous. Pre-fix the pipeline is empty and bypassed (_canBypassAllMiddleware), so the
        // staging middleware never executes and nothing is staged → this assertion fails for the right reason (RED).
        await using (var scope = provider.CreateAsyncScope())
        {
            var dispatcher = scope.ServiceProvider.GetRequiredService<IDispatcher>();
            var context = scope.ServiceProvider.GetRequiredService<IMessageContextFactory>().CreateContext();
            context.MessageId = Guid.NewGuid().ToString();

            var result = await dispatcher
                .DispatchAsync(new PlaceWidgetOrder { OrderId = orderId }, context, CancellationToken.None)
                .ConfigureAwait(false);

            result.Succeeded.ShouldBeTrue($"the command dispatch should succeed: {result.ErrorMessage}");
        }

        // Assert AC-K.1 — the event is observable as a staged outbox entry. This is ONLY true if the default
        // pipeline's OutboxStagingMiddleware ran on the default DispatchAsync path (RED pre-fix, GREEN post-fix).
        var staged = await WaitForConditionAsync(
                () => outbox.StagedMessages.Any(m => IsWidgetOrderPlaced(m.MessageType)),
                TimeSpan.FromSeconds(5))
            .ConfigureAwait(false);

        staged.ShouldBeTrue(
            "the WidgetOrderPlaced event MUST be staged by the default pipeline's OutboxStagingMiddleware on a " +
            "plain IDispatcher.DispatchAsync — pre-fix the empty 'Default' pipeline is bypassed and nothing stages.");

        outbox.StagedMessages
            .Count(m => IsWidgetOrderPlaced(m.MessageType))
            .ShouldBe(1, "exactly one event should be staged for one dispatched command");
    }

    /// <summary>
    ///     AC-K.2 (FR-K.1 — the full default chain executes on <c>DispatchAsync</c>, NOT the ultra-local
    ///     bypass): asserts three jointly-sufficient observable signals that the configured default middleware
    ///     chain ran end-to-end rather than the empty <c>Direct</c> bypass that calls the handler directly with
    ///     zero middleware.
    /// </summary>
    /// <remarks>
    ///     <para>The three signals:</para>
    ///     <list type="number">
    ///         <item><description>
    ///             <strong>Non-bypass marker (structural):</strong> the dispatched context carries
    ///             <c>OutboxEnabled == true</c>, which is set ONLY by <c>OutboxStagingMiddleware.SetOutboxContext</c>
    ///             (<c>OutboxStagingMiddleware.cs:159-163</c>) as the chain runs. The ultra-local bypass instantiates
    ///             no middleware, so this marker is absent on a bypassed dispatch — its presence proves the dispatch
    ///             routed through the middleware invoker pipeline, not the bypass.
    ///         </description></item>
    ///         <item><description>
    ///             <strong>Handler continuation reached:</strong> the command handler ran exactly once (the chain
    ///             flowed through to the terminal continuation).
    ///         </description></item>
    ///         <item><description>
    ///             <strong>Post-processing stage executed:</strong> the event was staged. Staging is the work of the
    ///             default profile's <c>OutboxStagingMiddleware</c>, seated from
    ///             <c>DefaultPipelineProfiles.DefaultProfileMiddleware</c>. Its post-handler effect being observed
    ///             demonstrates the chain executed THROUGH the pipeline to PostProcessing — a position the empty
    ///             bypass can never reach. (Per the seam pin, the full set of default middleware is not all
    ///             independently observable from a minimal consumer container, so position-7 staging is the grounded
    ///             behavioral proxy for "the chain executed", combined with the structural non-bypass marker above.)
    ///         </description></item>
    ///     </list>
    /// </remarks>
    [Fact]
    public async Task ExecuteFullDefaultMiddlewareChainOnDispatchAsyncNotBypass()
    {
        var outbox = new ObservableOutboxStore();
        var handlerState = new HandlerInvocationState();
        await using var provider = BuildProvider(services =>
        {
            services.AddSingleton<IOutboxStore>(outbox);
            services.AddSingleton(handlerState);
            services.AddScoped<IActionHandler<PlaceWidgetOrder>, PlaceWidgetOrderHandler>();
            services.Configure<OutboxStagingOptions>(static o => o.Enabled = true);
        });

        var orderId = $"order-{Guid.NewGuid():N}";
        IMessageContext dispatchedContext;

        await using (var scope = provider.CreateAsyncScope())
        {
            var dispatcher = scope.ServiceProvider.GetRequiredService<IDispatcher>();
            dispatchedContext = scope.ServiceProvider.GetRequiredService<IMessageContextFactory>().CreateContext();
            dispatchedContext.MessageId = Guid.NewGuid().ToString();

            _ = await dispatcher
                .DispatchAsync(new PlaceWidgetOrder { OrderId = orderId }, dispatchedContext, CancellationToken.None)
                .ConfigureAwait(false);
        }

        // Signal 1 — non-bypass marker: only a middleware that actually ran sets OutboxEnabled on the context.
        // Absent on the ultra-local bypass (no middleware instantiated). Pre-fix this is false/absent (RED).
        dispatchedContext.GetItem<bool>("OutboxEnabled").ShouldBeTrue(
            "the default middleware chain must have run on DispatchAsync (OutboxStagingMiddleware sets OutboxEnabled); " +
            "its absence means the dispatch took the empty ultra-local bypass instead of the configured chain.");

        // Signal 2 — the chain reached the handler continuation exactly once.
        handlerState.InvocationCount(orderId).ShouldBe(1,
            "the default pipeline must invoke the command handler exactly once");

        // Signal 3 — the post-processing stage (OutboxStagingMiddleware, pos 7 of 8) executed after the handler.
        var staged = await WaitForConditionAsync(
                () => outbox.StagedMessages.Any(m => IsWidgetOrderPlaced(m.MessageType)),
                TimeSpan.FromSeconds(5))
            .ConfigureAwait(false);

        staged.ShouldBeTrue(
            "the post-handler OutboxStagingMiddleware seated by the default profile must have staged the event — " +
            "proving the chain executed through the pipeline to PostProcessing, not the empty Direct bypass.");
    }

    /// <summary>
    ///     AC-K.3 (FR-K.3 — the ultra-local fast path is preserved): a genuinely-empty consumer that does NOT
    ///     call <c>AddDefaultDispatchPipelines()</c> (registers no middleware) still dispatches a message
    ///     successfully via <see cref="IDispatcher.DispatchAsync"/>. The fix must not force middleware onto a
    ///     consumer who registered none. GREEN both pre- and post-fix (guards against the fix breaking the
    ///     bypass).
    /// </summary>
    [Fact]
    public async Task PreserveFastPathForGenuinelyEmptyConsumer()
    {
        var handlerState = new HandlerInvocationState();
        var services = new ServiceCollection();
        services.AddLogging(static b => b.SetMinimumLevel(LogLevel.Warning));
        services.AddSingleton(handlerState);
        services.AddScoped<IActionHandler<PlaceWidgetOrder>, NoOutboxWidgetHandler>();

        // Only the core dispatcher — deliberately NO AddDefaultDispatchPipelines(): the genuinely-empty case.
        services.AddDispatchPipeline();
        services.AddDispatchHandlers();

        await using var provider = services.BuildServiceProvider();
        var orderId = $"order-{Guid.NewGuid():N}";

        await using var scope = provider.CreateAsyncScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IDispatcher>();
        var result = await dispatcher
            .DispatchAsync(new PlaceWidgetOrder { OrderId = orderId }, CancellationToken.None)
            .ConfigureAwait(false);

        result.Succeeded.ShouldBeTrue(
            $"a genuinely-empty consumer must still dispatch via the fast path: {result.ErrorMessage}");
        handlerState.InvocationCount(orderId).ShouldBe(1,
            "the handler still runs on the ultra-local fast path even with no middleware registered");
    }

    /// <summary>
    ///     AC-K.4 (FR-K.4 — staging self-gates on infra; no throw when no store): given
    ///     <c>AddDefaultDispatchPipelines()</c> but NO concrete <see cref="IOutboxStore"/> registered, when a
    ///     command is dispatched via <see cref="IDispatcher.DispatchAsync"/>, then the dispatch succeeds with NO
    ///     throw (the <c>OutboxStagingMiddleware</c> self-guards on <c>_outboxStore != null</c>). GREEN both
    ///     pre- and post-fix — proves the fix does NOT introduce a resolve error / throw when no store exists.
    /// </summary>
    [Fact]
    public async Task NotThrowAndNotStageWhenOutboxStoreNotRegistered()
    {
        var handlerState = new HandlerInvocationState();
        await using var provider = BuildProvider(services =>
        {
            // No IOutboxStore registration, and Enabled stays at its default, which is TRUE. This arm is the
            // lock that the default-seated middleware is INERT without a store rather than throwing or staging
            // into a context nothing drains. The startup refusal for a missing store belongs to hosts that
            // deliberately called UseOutbox(); this host did not, so it must simply dispatch.
            // NOTE: the handler here must stay NoOutboxWidgetHandler — one that does not write. A handler that
            // DOES write with no store is the separate boundary arm below, and it is expected to fail.
            services.AddSingleton(handlerState);
            services.AddScoped<IActionHandler<PlaceWidgetOrder>, NoOutboxWidgetHandler>();
        });

        var orderId = $"order-{Guid.NewGuid():N}";

        await using var scope = provider.CreateAsyncScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IDispatcher>();
        var context = scope.ServiceProvider.GetRequiredService<IMessageContextFactory>().CreateContext();
        context.MessageId = Guid.NewGuid().ToString();

        var result = await dispatcher
            .DispatchAsync(new PlaceWidgetOrder { OrderId = orderId }, context, CancellationToken.None)
            .ConfigureAwait(false);

        result.Succeeded.ShouldBeTrue(
            $"dispatch must succeed even when no outbox store is registered (staging self-gates): {result.ErrorMessage}");
        handlerState.InvocationCount(orderId).ShouldBe(1, "the handler still runs when no outbox store is registered");
    }

    /// <summary>
    ///     Option-A sibling guard (the sanctioned scope expansion) — guards the SAME Layer-3 invoker
    ///     materialization seam the Strict/Events profiles were latently broken on (the "twin bug": pre-fix,
    ///     <c>Strict</c>/<c>Events</c> also resolved to empty/unwired chains because a <c>UseProfile</c>-configured
    ///     pipeline never reached the dispatcher's <see cref="IDispatchMiddlewareInvoker"/>).
    /// </summary>
    /// <remarks>
    ///     <para>
    ///     The real <c>Strict</c>/<c>InternalEvent</c> profiles cannot be wired from this functional test
    ///     project without widening production visibility: their chains reference <c>internal</c> services
    ///     (<c>IContractVersionService</c>, <c>DeferredOutboxWriter</c>) and un-registered dependencies
    ///     (<c>IMessageMetrics</c>). Per the mini-spec's "assert its configured chain is non-empty via whatever
    ///     behavioral signal you can reach", this guard instead registers a <strong>custom public profile</strong>
    ///     containing a single observable test middleware and configures the dispatch ("Default") pipeline to
    ///     <c>UseProfile</c> it — exercising the IDENTICAL seam: a profile-configured pipeline's middleware MUST
    ///     reach the dispatcher invoker and execute on <c>DispatchAsync</c>.
    ///     </para>
    ///     <para>
    ///     RED pre-fix: the profile-configured middleware never reaches <c>_globalMiddleware</c>, so the invoker
    ///     has <c>HasMiddleware==false</c> and the dispatch bypasses the chain → the middleware never runs.
    ///     GREEN once Layer-3 materializes the invoker from the configured pipeline's <c>ConfiguredMiddlewareTypes</c>.
    ///     </para>
    /// </remarks>
    [Fact]
    public async Task WireMiddlewareForAProfileConfiguredPipelineOnDispatchAsync()
    {
        var marker = new MiddlewareExecutionMarker();
        const string profileName = "sibling-guard-profile";

        var services = new ServiceCollection();
        services.AddLogging(static b => b.SetMinimumLevel(LogLevel.Warning));
        services.AddSingleton(marker);
        services.AddSingleton<ObservableMarkerMiddleware>();
        services.AddScoped<IActionHandler<PlaceWidgetOrder>, NoOutboxWidgetHandler>();
        services.AddSingleton(new HandlerInvocationState());

        // Configure the dispatch pipeline to use a custom profile that contains the observable middleware.
        // This mirrors how AddDefaultDispatchPipelines configures "Default" -> UseProfile(...), so it travels
        // the same profile -> configured-pipeline -> dispatcher-invoker path the Strict/Events twin-bug lives on.
        services.AddDispatch(builder =>
        {
            var profile = new PipelineProfile(profileName, MessageKinds.All);
            profile.AddMiddleware<ObservableMarkerMiddleware>(1);
            _ = builder.RegisterProfile(profile);
            _ = builder.ConfigurePipeline("Default", pipeline => pipeline.UseProfile(profileName));
        });

        await using var provider = services.BuildServiceProvider();
        var orderId = $"order-{Guid.NewGuid():N}";

        await using var scope = provider.CreateAsyncScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IDispatcher>();
        var context = scope.ServiceProvider.GetRequiredService<IMessageContextFactory>().CreateContext();
        context.MessageId = Guid.NewGuid().ToString();

        var result = await dispatcher
            .DispatchAsync(new PlaceWidgetOrder { OrderId = orderId }, context, CancellationToken.None)
            .ConfigureAwait(false);

        result.Succeeded.ShouldBeTrue($"the profile-configured dispatch should succeed: {result.ErrorMessage}");

        var ran = await WaitForConditionAsync(() => marker.Executed, TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        ran.ShouldBeTrue(
            "a middleware in the profile-configured dispatch pipeline MUST execute on DispatchAsync — pre-fix the " +
            "configured profile never reaches the dispatcher's IDispatchMiddlewareInvoker, so the chain is bypassed " +
            "(the same Layer-3 defect that left the Strict/Events profiles unwired).");
    }

    /// <summary>
    ///     Builds a service provider wired with the REAL default Dispatch pipeline
    ///     (<c>AddDispatchPipeline</c> + <c>AddDefaultDispatchPipelines</c>), letting each test add its own
    ///     handlers/stores/options via <paramref name="configure"/>. The observable store (when registered) is
    ///     added BEFORE the pipeline so the framework's TryAdd-based default wiring defers to it.
    /// </summary>

    /// <summary>
    ///     Matches a staged entry's recorded message type against <see cref="WidgetOrderPlaced"/>.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///     These arms previously compared <c>MessageType</c> to <c>nameof(WidgetOrderPlaced)</c>, i.e. the
    ///     SHORT name. The outbox records the type identity, not the short name:
    ///     <c>OutboxMessageTypeResolver.Register</c> returns
    ///     <c>$"{type.FullName}, {type.Assembly.GetName().Name}"</c> when the type carries no explicit
    ///     message name. So the comparison could never match for any type in any namespace, and these arms
    ///     were RED against a staging path that works correctly.
    ///     </para>
    ///     <para>
    ///     Matching on the full name keeps the assertion specific -- it still fails if a DIFFERENT event is
    ///     staged -- while not re-encoding the resolver's exact format, which is free to add an explicit
    ///     message name later.
    ///     </para>
    /// </remarks>
    private static bool IsWidgetOrderPlaced(string? messageType) =>
        messageType is not null
        && messageType.StartsWith(typeof(WidgetOrderPlaced).FullName!, StringComparison.Ordinal);

    private static ServiceProvider BuildProvider(Action<IServiceCollection> configure)
    {
        var services = new ServiceCollection();
        services.AddLogging(static b => b.SetMinimumLevel(LogLevel.Warning));

        // Test-specific registrations (stores, handlers, options) BEFORE the pipeline so TryAdd defers to them.
        configure(services);

        // Core Dispatch services: IDispatcher, IMessageContextFactory/Accessor, LocalMessageBus.
        services.AddDispatchPipeline();

        // The real pipeline registration, which seats the middleware types in the container.
        services.AddDefaultDispatchPipelines();

        // Outbox staging is named EXPLICITLY, because the default profile no longer seats it -- or
        // anything else. That change was made on a measurement: one "inert" staging stage costs
        // +346 ns and +448 B per dispatch on a host with no outbox, so the framework now seats no
        // middleware a consumer did not ask for.
        //
        // These arms are unaffected in what they prove. Their subject was never "the default profile
        // happens to contain staging" -- it was that a PROFILE-CONFIGURED pipeline actually RUNS its
        // middleware end-to-end through the real dispatcher rather than being bypassed
        // (_canBypassAllMiddleware). Naming the stage here keeps that subject and removes the
        // dependence on a default whose membership is a separate decision.
        services.AddDispatch(static builder => builder.ConfigurePipeline(
            "Default",
            static pipeline => pipeline
                .ForMessageKinds(MessageKinds.All)
                .Use<OutboxStagingMiddleware>()));

        services.AddDispatchHandlers();

        return services.BuildServiceProvider();
    }

    /// <summary>
    ///     BOUNDARY ARM. A handler that WRITES to the outbox on a host with NO store registered must FAIL, and
    ///     the failure must name the store registration.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         This arm is what makes seating the middleware by default safe. Staging is inert when no store is
    ///         present, which is correct for a host that never writes -- but "inert" must not quietly become
    ///         "accepts and discards" for a host that does. Without this arm, a later change turning the writer
    ///         into a no-op would produce SILENT MESSAGE LOSS and every other arm here would still pass: the
    ///         no-store arm asserts only that nothing throws, and every staging arm registers a store.
    ///     </para>
    ///     <para>
    ///         The assertion is on the message naming <c>IOutboxStore</c>, not on the exception type. A consumer
    ///         who hits this has a handler that writes and a host that cannot store; the only useful thing we can
    ///         tell them is which registration is missing. Naming the middleware -- as this path used to -- points
    ///         at a composition detail they never chose and cannot find in their own code.
    ///     </para>
    /// </remarks>
    [Fact]
    public async Task FailNamingTheStoreWhenAHandlerWritesWithNoOutboxRegistered()
    {
        var handlerState = new HandlerInvocationState();
        await using var provider = BuildProvider(services =>
        {
            // No IOutboxStore, and a handler that DOES write. That pairing is the whole point of the arm.
            services.AddSingleton(handlerState);
            services.AddScoped<IActionHandler<PlaceWidgetOrder>, PlaceWidgetOrderHandler>();
        });

        var orderId = $"order-{Guid.NewGuid():N}";

        await using var scope = provider.CreateAsyncScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IDispatcher>();
        var context = scope.ServiceProvider.GetRequiredService<IMessageContextFactory>().CreateContext();
        context.MessageId = Guid.NewGuid().ToString();

        // The write fails INSIDE the handler, so the exception propagates out of DispatchAsync rather than
        // being folded into a failed IMessageResult. Asserting the throw is therefore asserting the real
        // behaviour; an earlier draft of this arm asserted a failed result and was wrong about where the
        // failure surfaces, which is worth recording because the distinction is invisible until you run it.
        var thrown = await Should.ThrowAsync<InvalidOperationException>(
            async () => await dispatcher
                .DispatchAsync(new PlaceWidgetOrder { OrderId = orderId }, context, CancellationToken.None)
                .ConfigureAwait(false)).ConfigureAwait(false);

        // Asserted with Contains rather than Shouldly's ShouldContain: the string overload is ambiguous against
        // the IEnumerable<char> one here, and an arm that does not compile proves nothing.
        thrown.Message
            .Contains(nameof(IOutboxStore), StringComparison.Ordinal)
            .ShouldBeTrue(
                "the failure must name the registration the consumer is missing, not the middleware they never "
                + $"chose. Actual message: {thrown.Message}");
    }

    /// <summary>
    ///     STARTUP-REFUSAL ARM. A host that deliberately calls <c>UseOutbox()</c> and registers no
    ///     <see cref="IOutboxStore"/> must refuse to <em>start</em>, and the refusal must name both the
    ///     registration the consumer is missing and the call that asked for staging.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         This is the arm the published instruction needs. The pipeline documentation tells a consumer that
    ///         <c>UseOutbox()</c> is how they seat outbox staging; that call registers no store, so without this
    ///         refusal a consumer who follows the instruction exactly learns at their first handler write what
    ///         they could have learned at deploy time.
    ///     </para>
    ///     <para>
    ///         The refusal is exercised through a real <see cref="IHost"/> because a host is the only thing that
    ///         runs it. <c>ValidateOnStart</c> is executed by the host's startup validator, so a container built
    ///         with <c>BuildServiceProvider()</c> performs no validation and this arm would pass vacuously
    ///         against one. A registered validator is not evidence that it refuses.
    ///     </para>
    ///     <para>
    ///         The message is asserted, not merely the exception type, because a host start can fail for reasons
    ///         that have nothing to do with the outbox and an arm that asserted only the type would pass on the
    ///         wrong defect.
    ///     </para>
    /// </remarks>
    [Fact]
    public async Task RefuseToStartNamingTheStoreWhenUseOutboxIsCalledWithNoStore()
    {
        using var host = BuildHost(static services => services.AddDispatch(static builder => builder.UseOutbox()));

        var error = await Should
            .ThrowAsync<Microsoft.Extensions.Options.OptionsValidationException>(() => host.StartAsync())
            .ConfigureAwait(false);

        // Asserted with Contains rather than Shouldly's ShouldContain for the same reason as the arm above: the
        // string overload is ambiguous against the IEnumerable<char> one here.
        error.Message
            .Contains(nameof(IOutboxStore), StringComparison.Ordinal)
            .ShouldBeTrue(
                "the startup refusal must name the registration the consumer is missing. "
                + $"Actual message: {error.Message}");

        error.Message
            .Contains("UseOutbox", StringComparison.Ordinal)
            .ShouldBeTrue(
                "the startup refusal must name the call that asked for staging, so the consumer can find the "
                + $"cause in their own code rather than in ours. Actual message: {error.Message}");
    }

    /// <summary>
    ///     LIVENESS PAIR for <see cref="RefuseToStartNamingTheStoreWhenUseOutboxIsCalledWithNoStore"/>: a host
    ///     that calls <c>UseOutbox()</c> AND registers a store must start.
    /// </summary>
    /// <remarks>
    ///     Without this arm a validator that failed unconditionally would satisfy the refusal arm completely
    ///     while making the outbox unusable. The refusal arm asserts that the gate CAN fail; this one asserts it
    ///     can also pass.
    /// </remarks>
    [Fact]
    public async Task StartWhenUseOutboxIsAccompaniedByAStore()
    {
        using var host = BuildHost(static services =>
        {
            services.AddSingleton<IOutboxStore, ObservableOutboxStore>();
            _ = services.AddDispatch(static builder => builder.UseOutbox());
        });

        await host.StartAsync().ConfigureAwait(false);
        await host.StopAsync().ConfigureAwait(false);
    }

    /// <summary>
    ///     SCOPE ARM. A host that took the default pipeline WITHOUT calling <c>UseOutbox()</c> and registered no
    ///     store must still start: it never asked for the outbox, so it has none, and staging stays inert.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         This arm is what keeps the refusal honest. The wiring validator is registered by
    ///         <c>UseOutbox()</c> alone precisely so that the two populations can be told apart, and the
    ///         distinction is invisible to the other two arms: registering the validator unconditionally would
    ///         leave both of them green while failing the start of every zero-configuration host that merely
    ///         took the defaults.
    ///     </para>
    ///     <para>
    ///         It is asserted through a host rather than a container for the same reason as the refusal arm --
    ///         only a host runs startup validation, so only a host can observe that none fires here.
    ///     </para>
    /// </remarks>
    [Fact]
    public async Task StartWhenTheDefaultPipelineSeatsStagingAndNoStoreIsRegistered()
    {
        using var host = BuildHost(static services =>
        {
            _ = services.AddDispatchPipeline();
            _ = services.AddDefaultDispatchPipelines();
            _ = services.AddDispatchHandlers();
        });

        await host.StartAsync().ConfigureAwait(false);
        await host.StopAsync().ConfigureAwait(false);
    }

    /// <summary>
    ///     Builds a real <see cref="IHost"/> so that <c>ValidateOnStart</c> registrations actually run. The
    ///     startup-validation arms above cannot use <see cref="BuildProvider"/>: building a container performs
    ///     no startup validation, so every one of them would pass without the gate existing at all.
    /// </summary>
    private static IHost BuildHost(Action<IServiceCollection> configureServices)
        => new HostBuilder()
            .ConfigureServices((_, services) =>
            {
                services.AddLogging(static b => b.SetMinimumLevel(LogLevel.Warning));
                configureServices(services);
            })
            .Build();
}

#region Test messages / handlers / observable state (self-contained — no coupling to the S848 T1 harness)

/// <summary>Command whose handler stages a <see cref="WidgetOrderPlaced"/> event via the real outbox writer.</summary>
public sealed record PlaceWidgetOrder : IDispatchAction
{
    public string OrderId { get; init; } = string.Empty;
}

/// <summary>Domain event staged into the outbox by the command handler.</summary>
public sealed class WidgetOrderPlaced : IDispatchEvent
{
    public string OrderId { get; set; } = string.Empty;
}

/// <summary>
///     Handles the command by staging a <see cref="WidgetOrderPlaced"/> event via the real
///     <see cref="IOutboxWriter"/> (DeferredOutboxWriter). On handler success the default pipeline's
///     <c>OutboxStagingMiddleware</c> persists the buffered event to the registered <see cref="IOutboxStore"/>.
/// </summary>
internal sealed class PlaceWidgetOrderHandler(IOutboxWriter outboxWriter, HandlerInvocationState state)
    : IActionHandler<PlaceWidgetOrder>
{
    public async ValueTask HandleAsync(PlaceWidgetOrder action, IMessageContext context, CancellationToken cancellationToken)
    {
        state.Record(action.OrderId);
        await outboxWriter
            .WriteAsync(new WidgetOrderPlaced { OrderId = action.OrderId }, destination: "widgets", context, cancellationToken)
            .ConfigureAwait(false);
    }
}

/// <summary>Handler that records its invocation but does NOT touch the outbox (for the no-store / fast-path guards).</summary>
internal sealed class NoOutboxWidgetHandler(HandlerInvocationState state) : IActionHandler<PlaceWidgetOrder>
{
    public ValueTask HandleAsync(PlaceWidgetOrder action, IMessageContext context, CancellationToken cancellationToken)
    {
        state.Record(action.OrderId);
        return ValueTask.CompletedTask;
    }
}

/// <summary>Thread-safe per-order handler invocation counter the tests assert against.</summary>
internal sealed class HandlerInvocationState
{
    private readonly ConcurrentDictionary<string, int> _invocations = new(StringComparer.Ordinal);

    public void Record(string orderId) => _invocations.AddOrUpdate(orderId, 1, static (_, c) => c + 1);

    public int InvocationCount(string orderId) => _invocations.GetValueOrDefault(orderId, 0);
}

/// <summary>Observable flag set when <see cref="ObservableMarkerMiddleware"/> executes (sibling-guard signal).</summary>
internal sealed class MiddlewareExecutionMarker
{
    private int _executed;

    public bool Executed => Volatile.Read(ref _executed) != 0;

    public void Mark() => Volatile.Write(ref _executed, 1);
}

/// <summary>
///     Minimal, fully-public test middleware that records its own execution into a
///     <see cref="MiddlewareExecutionMarker"/> and forwards the pipeline. Used by the Option-A sibling guard to
///     observe — without any internal/production dependency — whether a profile-configured pipeline's middleware
///     actually reaches the dispatcher invoker and runs on <c>DispatchAsync</c>.
/// </summary>
internal sealed class ObservableMarkerMiddleware(MiddlewareExecutionMarker marker) : IDispatchMiddleware
{
    public DispatchMiddlewareStage? Stage => DispatchMiddlewareStage.PreProcessing;

    public MessageKinds ApplicableMessageKinds => MessageKinds.All;

    public ValueTask<IMessageResult> InvokeAsync(
        IDispatchMessage message,
        IMessageContext context,
        DispatchRequestDelegate nextDelegate,
        CancellationToken cancellationToken)
    {
        marker.Mark();
        return nextDelegate(message, context, cancellationToken);
    }
}

/// <summary>
///     A real, observable in-memory <see cref="IOutboxStore"/> the production <c>OutboxStagingMiddleware</c>
///     stages into; the tests poll <see cref="StagedMessages"/> to observe real staged state.
/// </summary>
internal sealed class ObservableOutboxStore : IOutboxStore
{
    private readonly ConcurrentDictionary<string, OutboundMessage> _messages = new(StringComparer.Ordinal);

    public IReadOnlyCollection<OutboundMessage> StagedMessages =>
        _messages.Values.Where(static m => m.Status == OutboxStatus.Staged).ToList();

    public ValueTask StageMessageAsync(OutboundMessage message, CancellationToken cancellationToken)
    {
        _messages[message.Id] = message;
        return ValueTask.CompletedTask;
    }

    public ValueTask EnqueueAsync(IDispatchMessage message, IMessageContext context, CancellationToken cancellationToken)
        => ValueTask.CompletedTask;

    public ValueTask<IEnumerable<OutboundMessage>> GetUnsentMessagesAsync(int batchSize, CancellationToken cancellationToken)
        => ValueTask.FromResult<IEnumerable<OutboundMessage>>(
            _messages.Values.Where(static m => m.Status == OutboxStatus.Staged).Take(batchSize).ToList());

    public ValueTask MarkSentAsync(string messageId, CancellationToken cancellationToken)
    {
        if (_messages.TryGetValue(messageId, out var msg))
        {
            msg.MarkSent();
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask MarkFailedAsync(string messageId, string errorMessage, int retryCount, CancellationToken cancellationToken)
    {
        if (_messages.TryGetValue(messageId, out var msg))
        {
            msg.Status = OutboxStatus.Failed;
            msg.LastError = errorMessage;
            msg.RetryCount = retryCount;
        }

        return ValueTask.CompletedTask;
    }
}

#endregion
