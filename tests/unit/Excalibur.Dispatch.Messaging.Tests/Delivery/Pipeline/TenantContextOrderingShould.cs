// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery.Pipeline;

namespace Excalibur.Dispatch.Tests.Pipeline;

/// <summary>
/// The pipeline must refuse a configuration in which tenant context is READ before it is ESTABLISHED.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why this file exists at all.</b> An earlier version of this constraint was written against the
/// concrete types <c>InboxMiddleware</c>, <c>TenantIdentityMiddleware</c> and <c>ThrottlingMiddleware</c>.
/// All three are <c>public sealed</c>, so a test could not produce a violating pipeline: the probe did
/// not fail, IT COULD NOT RUN. A constraint that cannot be violated in a test is decorative, and that
/// version was correctly reverted rather than landed.
/// </para>
/// <para>
/// The capability marker is what makes the constraint armable, and the arms below are the proof: each
/// one declares ITS OWN middleware implementing the marker, so the test never has to impersonate a
/// framework type. That is also the property a CONSUMER relies on — their tenant-reading middleware
/// gets the guarantee by implementing the marker, which a list of our type names could never give them.
/// </para>
/// </remarks>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait("Component", "Dispatch.Core")]
public sealed class TenantContextOrderingShould : UnitTestBase
{
	/// <summary>
	/// SAFETY: a reader ordered before the establisher is REFUSED.
	/// </summary>
	[Fact]
	public void RefuseAReaderOrderedBeforeTheEstablisher()
	{
		// Same stage, so the STABLE sort preserves registration order: the reader really does land first.
		var middleware = new IDispatchMiddleware[]
		{
			new TestTenantReader(DispatchMiddlewareStage.PreProcessing),
			new TestTenantEstablisher(DispatchMiddlewareStage.PreProcessing),
		};

		var ex = Should.Throw<InvalidOperationException>(() => new DispatchPipeline(middleware));

		ex.Message.ShouldContain(nameof(TestTenantReader));
		ex.Message.ShouldContain(nameof(TestTenantEstablisher));
	}

	/// <summary>
	/// SAFETY, the ordering that matters rather than the registration order: a reader in an EARLIER
	/// stage is refused even though it was registered second.
	/// </summary>
	/// <remarks>
	/// Without this arm, an implementation that merely compared registration indices would pass. The
	/// property is about EXECUTION order, and the stage is what decides that.
	/// </remarks>
	[Fact]
	public void RefuseAReaderWhoseStageRunsEarlierThanTheEstablisher()
	{
		var middleware = new IDispatchMiddleware[]
		{
			new TestTenantEstablisher(DispatchMiddlewareStage.Authorization),
			new TestTenantReader(DispatchMiddlewareStage.PreProcessing),
		};

		_ = Should.Throw<InvalidOperationException>(() => new DispatchPipeline(middleware));
	}

	/// <summary>
	/// LIVENESS: the correct order is ACCEPTED. Without this, "refuse everything" passes safety.
	/// </summary>
	[Fact]
	public void AcceptAReaderOrderedAfterTheEstablisher()
	{
		var middleware = new IDispatchMiddleware[]
		{
			new TestTenantEstablisher(DispatchMiddlewareStage.PreProcessing),
			new TestTenantReader(DispatchMiddlewareStage.Authorization),
		};

		_ = Should.NotThrow(() => new DispatchPipeline(middleware));
	}

	/// <summary>
	/// LIVENESS: a pipeline with no tenant markers at all is untouched by this rule.
	/// </summary>
	/// <remarks>
	/// This is the arm that keeps the check from being a tax on every other pipeline, and it is the
	/// shape of every pipeline we ship by default — nothing in the framework currently implements
	/// <see cref="IRequiresTenantContext"/>.
	/// </remarks>
	[Fact]
	public void AcceptAPipelineWithNoTenantMarkers()
	{
		var middleware = new IDispatchMiddleware[]
		{
			new TestUnmarked(DispatchMiddlewareStage.PreProcessing),
			new TestUnmarked(DispatchMiddlewareStage.Authorization),
		};

		_ = Should.NotThrow(() => new DispatchPipeline(middleware));
	}

	/// <summary>
	/// LIVENESS: a reader with NO establisher registered is accepted, because there is no ordering
	/// relation to violate.
	/// </summary>
	/// <remarks>
	/// Recorded as a deliberate decision rather than an oversight: whether a reader with no establisher
	/// should itself be refused is a SEPARATE question from ordering, and this change does not decide
	/// it. If it is ever ruled, this arm is the one that must flip.
	/// </remarks>
	[Fact]
	public void AcceptAReaderWhenNothingEstablishesTenantContext()
	{
		var middleware = new IDispatchMiddleware[] { new TestTenantReader(DispatchMiddlewareStage.PreProcessing) };

		_ = Should.NotThrow(() => new DispatchPipeline(middleware));
	}

	/// <summary>
	/// SAFETY, the asymmetry the full-set check could not see: the establisher is filtered out for a
	/// message kind the reader still runs for, so the reader observes no tenant. REFUSED.
	/// </summary>
	/// <remarks>
	/// Ordering alone accepts this composition — the establisher precedes the reader in the full set, so
	/// the pair is correctly ordered. What breaks it is REMOVAL: execution filters by message kind, and on
	/// the Event and Document paths the establisher is simply not there. A check over the full set reports
	/// "nothing to violate" while the reader runs untenanted on two of the three kinds.
	/// </remarks>
	[Fact]
	public void RefuseAReaderWhoseEstablisherIsFilteredAwayForAMessageKindItStillRunsFor()
	{
		var middleware = new IDispatchMiddleware[]
		{
			new TestTenantEstablisher(DispatchMiddlewareStage.PreProcessing, MessageKinds.Action),
			new TestTenantReader(DispatchMiddlewareStage.Authorization),
		};

		var ex = Should.Throw<InvalidOperationException>(() => new DispatchPipeline(middleware));

		ex.Message.ShouldContain(nameof(TestTenantReader));
		ex.Message.ShouldContain("Event");
	}

	/// <summary>
	/// LIVENESS: the reader scoped to the kinds its establisher covers is ACCEPTED.
	/// </summary>
	/// <remarks>
	/// Without this the arm above is satisfied by refusing every kind-scoped pipeline, which would make the
	/// rule a tax on the one composition it is meant to teach consumers to write.
	/// </remarks>
	[Fact]
	public void AcceptAReaderScopedToTheSameMessageKindsAsItsEstablisher()
	{
		var middleware = new IDispatchMiddleware[]
		{
			new TestTenantEstablisher(DispatchMiddlewareStage.PreProcessing, MessageKinds.Action),
			new TestTenantReader(DispatchMiddlewareStage.Authorization, MessageKinds.Action),
		};

		_ = Should.NotThrow(() => new DispatchPipeline(middleware));
	}

	/// <summary>
	/// LIVENESS: an establisher covering every kind the reader runs for is ACCEPTED even though the
	/// establisher is narrower than All.
	/// </summary>
	[Fact]
	public void AcceptAnEstablisherWiderThanItsReader()
	{
		var middleware = new IDispatchMiddleware[]
		{
			new TestTenantEstablisher(DispatchMiddlewareStage.PreProcessing, MessageKinds.Action | MessageKinds.Event),
			new TestTenantReader(DispatchMiddlewareStage.Authorization, MessageKinds.Event),
		};

		_ = Should.NotThrow(() => new DispatchPipeline(middleware));
	}

	/// <summary>
	/// SAFETY, and the arm that proves the kind loop must span every COMBINATION of flags rather than one
	/// value per flag: under a non-monotone applicability strategy the only unsafe kind value is a
	/// composite one.
	/// </summary>
	/// <remarks>
	/// <para>
	/// A message type implementing more than one of the message interfaces presents more than one flag at
	/// once, and the applicability predicate is a consumer-replaceable service, so it need not agree with
	/// itself across combinations. <see cref="OneBitOnlyEstablisherStrategy"/> admits the establisher only
	/// for a single-flag dispatch and the reader only for a multi-flag one, so every one of
	/// <c>Action</c>, <c>Event</c>, <c>Document</c> is safe and <c>Action|Event</c> is not.
	/// </para>
	/// <para>
	/// MUTANT, so this arm is not taken on faith: change the rule's loop bound from
	/// <c>(int)MessageKinds.All</c> to iterating the three single flags and this arm goes GREEN while
	/// every other arm in this file stays green. That is the shape of the defect — a check complete
	/// against a predicate it does not control.
	/// </para>
	/// </remarks>
	[Fact]
	public void RefuseAReaderUnsafeOnlyForACompositeMessageKind()
	{
		var middleware = new IDispatchMiddleware[]
		{
			new TestTenantEstablisher(DispatchMiddlewareStage.PreProcessing, MessageKinds.Action),
			new TestTenantReader(DispatchMiddlewareStage.Authorization, MessageKinds.Event),
		};

		var ex = Should.Throw<InvalidOperationException>(
			() => new DispatchPipeline(middleware, new OneBitOnlyEstablisherStrategy()));

		ex.Message.ShouldContain(nameof(TestTenantReader));
	}

	// NO ARM FOR THE RULE'S ALL-KINDS EARLY-OUT, and the absence is deliberate rather than an omission.
	// One was written here and DELETED after its mutant came back green: disabling the early-out reddens
	// nothing. The property is unobservable, which is also why the early-out is safe. The applicability
	// strategy is shown only an entry's applicable kinds and the dispatch's kinds, so when every entry
	// reports MessageKinds.All no strategy can admit one entry and refuse another -- the asymmetric
	// subsequence the rule looks for cannot exist, with or without the early-out. An arm asserting that
	// such a pipeline is accepted passes for both implementations, which is the definition of vacuous.

	/// <summary>
	/// Admits the establisher only for a single-flag dispatch and the reader only for a multi-flag one, so
	/// the unsafe subsequence exists at no single-flag kind value.
	/// </summary>
	private sealed class OneBitOnlyEstablisherStrategy : IMiddlewareApplicabilityStrategy
	{
		public MessageKinds DetermineMessageKinds<T>(T message)
			where T : IDispatchMessage => MessageKinds.All;

		public bool ShouldApplyMiddleware(MessageKinds applicableKinds, MessageKinds messageKinds)
		{
			var bits = System.Numerics.BitOperations.PopCount((uint)messageKinds);
			return applicableKinds == MessageKinds.Action ? bits == 1 : bits > 1;
		}
	}

	private abstract class MarkerMiddlewareBase(
		DispatchMiddlewareStage stage,
		MessageKinds kinds = MessageKinds.All) : IDispatchMiddleware
	{
		public DispatchMiddlewareStage? Stage { get; } = stage;

		public MessageKinds ApplicableMessageKinds { get; } = kinds;

		public ValueTask<IMessageResult> InvokeAsync(
			IDispatchMessage message,
			IMessageContext context,
			DispatchRequestDelegate nextDelegate,
			CancellationToken cancellationToken) => nextDelegate(message, context, cancellationToken);
	}

	private sealed class TestTenantReader(DispatchMiddlewareStage stage, MessageKinds kinds = MessageKinds.All)
		: MarkerMiddlewareBase(stage, kinds), IRequiresTenantContext;

	private sealed class TestTenantEstablisher(DispatchMiddlewareStage stage, MessageKinds kinds = MessageKinds.All)
		: MarkerMiddlewareBase(stage, kinds), IEstablishesTenantContext;

	private sealed class TestUnmarked(DispatchMiddlewareStage stage) : MarkerMiddlewareBase(stage);
}
