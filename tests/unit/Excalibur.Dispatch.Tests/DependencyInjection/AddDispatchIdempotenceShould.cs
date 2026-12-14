// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Configuration;
using Excalibur.Dispatch.Transport;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Tests.DependencyInjection;

/// <summary>
/// Consumer-override regression tests: a consumer's pre-registration of a core Dispatch singleton
/// survives a subsequent <c>AddDispatch</c> call (<c>TryAdd</c> first-wins), and a second
/// <c>AddDispatch(configure)</c> is accepted, invokes its configure lambda, and registers no
/// non-benign descriptor.
/// </summary>
/// <remarks>
/// <para>
/// Complements the minimal-wiring conformance idempotence pin — that proves the descriptor-count
/// invariant; these prove the consumer-override invariant.
/// </para>
/// <para>
/// Superseded wording, quoted so anyone who absorbed it recognises it: "a second
/// <c>AddDispatch(configure)</c> invocation is a no-op and does NOT invoke the second configure
/// lambda." That is the opposite of the contract this file's own
/// <c>SecondAddDispatchConfigure_IsAcceptedRatherThanRefused</c> asserts, and it had sat above that
/// arm since the contract changed. The second lambda RUNS, and both configures' effects reach one
/// materialised pipeline — pinned by the two-caller and replayed-action arms in
/// <c>DispatchCompositionIsContinuableShould</c>.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
[Trait("Pattern", "DI-IDEMPOTENCE")]
public sealed class AddDispatchIdempotenceShould
{
	[Fact]
	public void ConsumerSingletonBeforeAddDispatch_CustomMiddlewareApplicabilityStrategyWins()
	{
		var services = new ServiceCollection();
		var custom = new FakeMiddlewareApplicabilityStrategy();

		_ = services.AddSingleton<IMiddlewareApplicabilityStrategy>(custom);
		_ = services.AddDispatch();

		using var sp = services.BuildServiceProvider();
		var resolved = sp.GetRequiredService<IMiddlewareApplicabilityStrategy>();

		resolved.ShouldBeSameAs(custom);
	}

	[Fact]
	public void ConsumerSingletonBeforeAddDispatch_CustomPipelineProfileRegistryWins()
	{
		// PipelineProfileRegistry is internal; use the IPipelineProfileRegistry
		// abstraction (its public contract) as the override surface.
		var services = new ServiceCollection();
		var custom = new FakePipelineProfileRegistry();

		_ = services.AddSingleton<IPipelineProfileRegistry>(custom);
		_ = services.AddDispatch(static _ => { });

		using var sp = services.BuildServiceProvider();
		var resolved = sp.GetRequiredService<IPipelineProfileRegistry>();

		resolved.ShouldBeSameAs(custom);
	}

	[Fact]
	public void ConsumerTypeRegistrationBeforeAddDispatch_CustomPipelineProfileRegistryWins()
	{
		// txmwh9 (Reviewer 15438, SA 15441): the guard whitelists ONLY the framework-default registration
		// (ImplementationType == typeof(PipelineProfileRegistry) && ImplementationInstance is null && no factory),
		// so a consumer's TYPE-registration override must also survive AddDispatch — not just an instance form.
		// RED on the unconditional Replace (it clobbers the type-reg too); this fact RED-proves the discriminator
		// is ImplementationType-based, not instance-presence-based (an instance-only guard would re-clobber this).
		var services = new ServiceCollection();
		_ = services.AddSingleton<IPipelineProfileRegistry, FakePipelineProfileRegistry>();

		_ = services.AddDispatch(static _ => { });

		using var sp = services.BuildServiceProvider();
		_ = sp.GetRequiredService<IPipelineProfileRegistry>().ShouldBeOfType<FakePipelineProfileRegistry>();
	}

	[Fact]
	public void ConsumerFactoryRegistrationBeforeAddDispatch_CustomPipelineProfileRegistryWins()
	{
		// txmwh9 (Reviewer 15438): a consumer FACTORY registration exposes no instance at ctor-time, so a guard
		// keyed on ImplementationInstance-presence would still clobber it. The framework-default whitelist leaves
		// it untouched. RED on the unconditional Replace; GREEN on the guarded fix — the third override shape.
		var services = new ServiceCollection();
		_ = services.AddSingleton<IPipelineProfileRegistry>(static _ => new FakePipelineProfileRegistry());

		_ = services.AddDispatch(static _ => { });

		using var sp = services.BuildServiceProvider();
		_ = sp.GetRequiredService<IPipelineProfileRegistry>().ShouldBeOfType<FakePipelineProfileRegistry>();
	}

	[Fact]
	public void NoConsumerOverride_BuilderConfiguredRegistryRemainsAuthoritative()
	{
		// txmwh9 paired guard (SA 15429): with NO consumer-provided IPipelineProfileRegistry, the builder's
		// configured registry MUST stay authoritative at resolve time — i.e. K rb4g4b's registry-split fix must
		// remain intact. The default profile (self-registered by the PipelineProfileRegistry ctor) must resolve,
		// so the default pipeline (OutboxStaging) still runs. This is the lock that stops a future txmwh9 fix
		// from re-opening K while satisfying S794 — mechanism-independent (holds under guarded-Replace AND adopt).
		var services = new ServiceCollection();

		_ = services.AddDispatch(static _ => { });

		using var sp = services.BuildServiceProvider();
		var registry = sp.GetRequiredService<IPipelineProfileRegistry>();

		_ = registry.GetProfile(DefaultPipelineProfiles.Default).ShouldNotBeNull(
			"with no consumer override the builder-configured registry must be authoritative and expose the " +
			"default profile (K rb4g4b registry-split fix must not regress)");
	}

	[Fact]
	public void SecondAddDispatchConfigure_IsAcceptedRatherThanRefused()
	{
		var services = new ServiceCollection();
		var firstConfigureInvoked = 0;
		var secondConfigureInvoked = 0;

		_ = services.AddDispatch(dispatch =>
		{
			firstConfigureInvoked++;
			_ = dispatch;
		});

		// A second AddDispatch(configure) on one collection must be ACCEPTED. Two independently-authored
		// libraries may each configure dispatch on the same collection, and the conformance kit's
		// idempotence gate invokes a consumer's whole registration action twice to prove that is safe --
		// MinimalWiringConformanceTestKit<T>.ExecuteIdempotenceGate. Microsoft's equivalent accumulates
		// rather than refusing: two calls to services.Configure<TOptions> both apply.
		//
		// An earlier revision of this arm asserted a throw. That contract was wrong and is quoted here so
		// it stays recognisable: "The first call materialises the pipeline, so a second configure lambda
		// cannot be applied. It must be REFUSED, not silently dropped." Refusing broke Gate_Idempotence
		// for every consumer deriving the kit.
		Should.NotThrow(() =>
			services.AddDispatch(dispatch =>
			{
				secondConfigureInvoked++;
				_ = dispatch;
			}));

		firstConfigureInvoked.ShouldBe(1);

		// The second lambda RUNS. This is the liveness half: an accepted call that never invoked the
		// consumer's configure would satisfy "does not throw" while doing nothing at all.
		secondConfigureInvoked.ShouldBe(1,
			"the second configure lambda must be invoked, not skipped -- a call that is accepted and " +
			"then ignored is the silent drop this contract exists to prevent");

		// Not asserted HERE, but it does hold and it is asserted elsewhere: both configures' EFFECTS
		// survive into one materialised pipeline. DispatchCompositionIsContinuableShould pins it on the
		// observable that matters -- the middleware count the dispatcher actually composed -- which this
		// arm's invocation counters cannot see.
		//
		// Superseded wording, quoted so anyone who absorbed it recognises it: "AddDispatch(configure)
		// still calls Build() per call, so that does not yet hold ... asserting it now would encode a
		// guarantee the code does not keep." Build() does still run per call, but it is the
		// materialisation that is guarded, not the accumulation: every builder over one collection shares
		// one DispatchBuilderState, so the second configure accumulates into the state the registered
		// pipeline reads at resolution time.
	}

	[Fact]
	public void IdempotenceAcrossDoubleBuildScenario_DescriptorCountStable()
	{
		var services = new ServiceCollection();

		_ = services.AddDispatch(static dispatch => dispatch.ConfigurePipeline("default", static _ => { }));
		var nonBenignAfterFirst = CountNonBenignDescriptors(services);

		// An ACCEPTED second call must leave the collection's non-benign registrations exactly as it
		// found them. This is the descriptor-level form of the idempotence the conformance kit asserts at
		// the container level, and with the repeat call now accepted it is a real assertion rather than a
		// property of a method that threw before it could register anything.
		Should.NotThrow(() =>
			services.AddDispatch(static dispatch => dispatch.ConfigurePipeline("unused", static _ => { })));
		var nonBenignAfterSecond = CountNonBenignDescriptors(services);

		nonBenignAfterSecond.ShouldBe(nonBenignAfterFirst,
			$"Second AddDispatch(configure) must not register any non-benign descriptors " +
			$"(IConfigureOptions / IPostConfigureOptions / IValidateOptions are benign options-pipeline " +
			$"additions per the MinimalWiring benign-drift whitelist). " +
			$"First-call non-benign count={nonBenignAfterFirst}, second-call non-benign count={nonBenignAfterSecond}.");
	}

	[Fact]
	public void RepeatedAddDispatchPipeline_AccumulatesNoDescriptors()
	{
		// Microsoft's convention is that a registration extension is safe to call repeatedly, and a
		// consumer composing from several of our own entry points reaches this path more than once
		// without any reason to suspect accumulation. This arm measures the WHOLE descriptor list, not
		// the non-benign subset -- options-pipeline additions are exactly where accumulation was
		// reported, so excluding them would make the arm unable to see its own subject.
		var services = new ServiceCollection();

		_ = services.AddDispatchPipeline();
		var afterFirst = services.Select(DescribeDescriptor).ToList();

		_ = services.AddDispatchPipeline();
		var afterSecond = services.Select(DescribeDescriptor).ToList();

		var added = afterSecond.Skip(afterFirst.Count).ToList();

		added.ShouldBeEmpty(
			"A second AddDispatchPipeline() must add no descriptors. Added: "
			+ string.Join(", ", added));
	}

	private static string DescribeDescriptor(ServiceDescriptor descriptor) =>
		$"{descriptor.ServiceType.FullName}({descriptor.Lifetime})";

	private static int CountNonBenignDescriptors(IServiceCollection services)
	{
		var count = 0;
		foreach (var descriptor in services)
		{
			if (!IsBenignOptionsDescriptor(descriptor))
			{
				count++;
			}
		}
		return count;
	}

	private static bool IsBenignOptionsDescriptor(ServiceDescriptor descriptor)
	{
		var svcType = descriptor.ServiceType;
		if (!svcType.IsGenericType)
		{
			return false;
		}
		var def = svcType.GetGenericTypeDefinition();
		return def == typeof(Microsoft.Extensions.Options.IConfigureOptions<>)
			|| def == typeof(Microsoft.Extensions.Options.IPostConfigureOptions<>)
			|| def == typeof(Microsoft.Extensions.Options.IValidateOptions<>);
	}

	private sealed class FakeMiddlewareApplicabilityStrategy : IMiddlewareApplicabilityStrategy
	{
		public MessageKinds DetermineMessageKinds<T>(T message) where T : IDispatchMessage => MessageKinds.None;

		public bool ShouldApplyMiddleware(MessageKinds applicableKinds, MessageKinds messageKinds) => true;
	}

	private sealed class FakePipelineProfileRegistry : IPipelineProfileRegistry
	{
		public IPipelineProfile? GetProfile(string profileName) => null;

		public void RegisterProfile(IPipelineProfile profile) { }

		public IEnumerable<string> GetProfileNames() => [];

		public bool RemoveProfile(string profileName) => false;

		public void SetDefaultProfile(string profileName) { }

		public string? GetDefaultProfileName() => null;
	}
}