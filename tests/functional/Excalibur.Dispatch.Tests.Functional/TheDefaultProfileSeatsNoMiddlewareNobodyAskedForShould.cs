// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Options.Middleware;

namespace Excalibur.Dispatch.Tests.Functional;

/// <summary>
/// The default pipeline profile charges a host nothing for middleware it did not ask for, and a host that
/// asked for no outbox still dispatches normally.
/// </summary>
/// <remarks>
/// <para>
/// <b>WHY THIS EXISTS.</b> The default profile was deliberately emptied on a measurement: seating one
/// outbox staging stage and nothing else costs about 419 ns and 688 B per dispatch against 73.8 ns and
/// 240 B for an empty profile, so an "inert" stage costs roughly +346 ns and +448 B on every dispatch of
/// every host that has no outbox. That decision was recorded in prose and in a benchmark, and <b>nothing
/// asserted it</b> — the profile's membership could drift back to non-empty and every existing arm in
/// this subsystem would still pass, because the staging middleware short-circuits when no store is
/// resolvable. Nothing stages, nothing throws, the handler runs, and the only symptom is cost.
/// </para>
/// <para>
/// <b>THE STRUCTURAL ARM IS THE LOAD-BEARING ONE, AND IT IS STRUCTURAL ON PURPOSE.</b> A behavioural
/// assertion cannot see this defect at all: "nothing was staged" is satisfied by a seated-but-inert stage
/// exactly as it is by an absent one. So the arm reads the profile's membership directly. Its
/// RED-detecting mutant is to seat anything in <c>CreateDefaultProfile</c> — the two behavioural arms
/// here stay green under that mutation, which is the whole reason the structural one has to exist.
/// </para>
/// <para>
/// <b>WHAT THIS CLASS DOES NOT COVER.</b> Whether the default profile SHOULD seat staging for a host that
/// registered an outbox store is a separate question, and the answer is yes — registering a store is the
/// consumer asking, which is the discriminator ASP.NET Core uses for <c>UseAuthentication</c>. The arms
/// that bind that behaviour are written and RED-proven but are not here: the seating decision has to be
/// taken where the pipeline is built and the service provider is available, and that seam carries
/// consumer-override semantics that are not safe to change alongside a cost guarantee. The arms live with
/// the tracked work for it.
/// </para>
/// </remarks>
[Trait("Category", "Functional")]
[Trait("Component", "Dispatch")]
public sealed class TheDefaultProfileSeatsNoMiddlewareNobodyAskedForShould
{
	/// <summary>
	/// COST: a store-less host's default profile names no middleware at all.
	/// </summary>
	/// <remarks>
	/// The arm the subsystem was missing. RED-detecting mutant: add any entry to the default profile in
	/// <c>DefaultPipelineProfiles.CreateDefaultProfile</c>. Measured against that mutation, the two
	/// behavioural arms below stay GREEN and this one fails — which is the reason a structural assertion
	/// is correct here rather than lazy.
	/// </remarks>
	[Fact]
	public void SeatNoMiddlewareAtAllWhenNoStoreIsRegistered()
	{
		using var provider = BuildHostWithoutNamingTheStage(static services =>
		{
			services.AddSingleton(new HandlerInvocationState());
			services.AddScoped<IActionHandler<PlaceWidgetOrder>, NoOutboxWidgetHandler>();
			services.Configure<OutboxStagingOptions>(static o => o.Enabled = true);
		});

		var profile = provider.GetRequiredService<IPipelineProfileRegistry>().GetProfile("default");

		profile.ShouldNotBeNull("the default profile must exist whether or not it names anything.");
		profile.MiddlewareEntries.ShouldBeEmpty(
			"a consumer who registered no outbox must pay for no stage. An inert staging stage is not a "
			+ "free one, and charging every store-less dispatch for it is the decision that emptied this "
			+ "profile in the first place.");
	}

	/// <summary>
	/// LIVENESS: a host with no outbox still dispatches.
	/// </summary>
	/// <remarks>
	/// Without this arm the cost assertion above is satisfied by a profile system that seats nothing
	/// because it is broken. Seating nothing and dispatching nothing are not the same outcome, and only
	/// one of them is correct.
	/// </remarks>
	[Fact]
	public async Task StillDispatchWhenNoStoreIsRegistered()
	{
		var state = new HandlerInvocationState();
		await using var provider = BuildHostWithoutNamingTheStage(services =>
		{
			services.AddSingleton(state);
			services.AddScoped<IActionHandler<PlaceWidgetOrder>, NoOutboxWidgetHandler>();
			services.Configure<OutboxStagingOptions>(static o => o.Enabled = true);
		});

		var orderId = await DispatchOneOrderAsync(provider).ConfigureAwait(false);

		state.InvocationCount(orderId).ShouldBe(
			1,
			"a host with no outbox must still dispatch normally. An empty default profile is a cost "
			+ "decision, never a reason for a message not to reach its handler.");

		provider.GetService<IOutboxStore>().ShouldBeNull(
			"precondition for this arm: if a store were resolvable it would be asserting the wrong case "
			+ "and would pass for the wrong reason.");
	}

	/// <summary>
	/// A consumer who turned staging off is honoured even with a store registered.
	/// </summary>
	/// <remarks>
	/// The escape hatch, asserted so that any future registration-derived default cannot outrank an
	/// explicit instruction. A consumer may register a store for the publishing side and want no staging
	/// on the dispatch path; <c>OutboxStagingOptions.Enabled</c> is how they say so.
	/// </remarks>
	[Fact]
	public async Task NotStageWhenTheConsumerDisabledStaging()
	{
		var outbox = new ObservableOutboxStore();
		await using var provider = BuildHostWithoutNamingTheStage(services =>
		{
			services.AddSingleton<IOutboxStore>(outbox);
			services.AddSingleton(new HandlerInvocationState());
			services.AddScoped<IActionHandler<PlaceWidgetOrder>, NoOutboxWidgetHandler>();
			services.Configure<OutboxStagingOptions>(static o => o.Enabled = false);
		});

		await DispatchOneOrderAsync(provider).ConfigureAwait(false);

		outbox.StagedMessages.ShouldBeEmpty(
			"a consumer who set Enabled to false asked for no staging, and nothing derived from a "
			+ "registration may override an explicit instruction.");
	}

	/// <summary>
	/// Builds a provider through the production registration path WITHOUT naming the staging stage.
	/// </summary>
	/// <remarks>
	/// The sibling suite for this subsystem names the stage explicitly, because its subject is whether a
	/// profile-configured pipeline RUNS end to end. This one must not: its subject is what the default
	/// profile contains on its own, so naming anything would make every arm vacuous.
	/// </remarks>
	private static ServiceProvider BuildHostWithoutNamingTheStage(Action<IServiceCollection> configure)
	{
		var services = new ServiceCollection();
		services.AddLogging(static b => b.SetMinimumLevel(LogLevel.Warning));

		configure(services);

		services.AddDispatchPipeline();
		services.AddDefaultDispatchPipelines();
		services.AddDispatchHandlers();

		return services.BuildServiceProvider();
	}

	/// <summary>
	/// Dispatches one command through the real three-argument dispatch and returns its order id.
	/// </summary>
	/// <remarks>
	/// The three-argument overload is deliberate: the two-argument extension has an ultra-local fast arm
	/// that bypasses the pipeline independently of anything under test here, which would make the
	/// behavioural arms vacuous.
	/// </remarks>
	private static async Task<string> DispatchOneOrderAsync(ServiceProvider provider)
	{
		var orderId = $"order-{Guid.NewGuid():N}";

		await using var scope = provider.CreateAsyncScope();

		var dispatcher = scope.ServiceProvider.GetRequiredService<IDispatcher>();
		var context = scope.ServiceProvider.GetRequiredService<IMessageContextFactory>().CreateContext();
		context.MessageId = Guid.NewGuid().ToString();

		var result = await dispatcher
			.DispatchAsync(new PlaceWidgetOrder { OrderId = orderId }, context, CancellationToken.None)
			.ConfigureAwait(false);

		result.Succeeded.ShouldBeTrue($"the command dispatch should succeed: {result.ErrorMessage}");

		return orderId;
	}
}
