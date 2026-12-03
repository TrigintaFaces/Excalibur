// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.EventSourcing.Projections;
using Excalibur.EventSourcing.Queries;
using Excalibur.EventSourcing.Subscriptions;

namespace Excalibur.EventSourcing.Tests.Projections;

/// <summary>
/// The inline cursor's checkpoint store is SOURCE-AFFINE: it comes from the selected
/// <c>InlineProjectionSource</c>, and a container registration does not displace it.
/// </summary>
/// <remarks>
/// <para>
/// This locks an invariant that is easy to break while trying to fix something else, so the reason is
/// recorded here rather than left to be rediscovered. The inline reader, the generation control and the
/// checkpoints must all come from one source. If the roster is read from a different store than the one
/// the cursor advances, the control reports a generation the reader is not serving — and the symptom is
/// an unrelated-looking "projection generation is not bound to subscription" at cut-over.
/// </para>
/// <para>
/// <b>Preferring a consumer-registered store here is NOT the fix for that discard, and was measured to
/// break this.</b> Inverting the precedence makes a host's explicit
/// <c>AddSqlServerSubscriptionCheckpointStore(...)</c> win, which looks right — the consumer named a
/// connection factory, database and schema, and having them silently discarded in favour of the event
/// store's binding is a real defect. But it also severs the affinity above, which is the worse of the
/// two: the discard puts checkpoints in an unexpected database, while the severance makes the control
/// and the reader disagree about which generation is live.
/// </para>
/// <para>
/// So the discard is real and this is not its fix. Closing it needs a way to express "checkpoints live
/// here" for the inline path — the source's store is built from the event-store binding with no override
/// — plus a refusal when a host's registration and the source disagree, mirroring the reader-affinity
/// guard that already throws rather than choosing silently.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
public sealed class InlineCheckpointPrecedenceShould
{
	[Fact]
	public void Keep_the_source_store_when_a_container_registration_also_exists()
	{
		var query = A.Fake<IGlobalStreamQuery>();
		var sourceCheckpoints = A.Fake<ISubscriptionCheckpointStore>();
		var containerCheckpoints = A.Fake<ISubscriptionCheckpointStore>();

		var services = new ServiceCollection();
		_ = services.AddSingleton(query);
		_ = services.AddSingleton(new InlineProjectionSource("test-identity", sourceCheckpoints, query));
		_ = services.AddSingleton(containerCheckpoints);

		using var provider = services.BuildServiceProvider();

		InlineProjectionCoordinator.ResolveCheckpoints(provider).ShouldBeSameAs(
			sourceCheckpoints,
			"the reader, the generation control and the checkpoints must come from one source; reading "
			+ "the roster from a different store than the cursor advances makes the control report a "
			+ "generation the reader is not serving");
	}

	[Fact]
	public void Fall_back_to_the_container_when_no_source_is_selected()
	{
		// The other half of the precedence: providers that register no InlineProjectionSource rely on the
		// container, so an affinity rule must not strand them.
		var containerCheckpoints = A.Fake<ISubscriptionCheckpointStore>();

		var services = new ServiceCollection();
		_ = services.AddSingleton(A.Fake<IGlobalStreamQuery>());
		_ = services.AddSingleton(containerCheckpoints);
		_ = services.AddSingleton(A.Fake<ISubscriptionCheckpointDurability>());

		using var provider = services.BuildServiceProvider();

		InlineProjectionCoordinator.ResolveCheckpoints(provider).ShouldBeSameAs(containerCheckpoints);
	}

	[Fact]
	public void Refuse_a_reader_replaced_independently_of_its_checkpoint_binding()
	{
		// Checkpoints record where a SPECIFIC reader reached, so swapping the reader alone invalidates
		// them. This guard already existed and is the precedent for how the checkpoint-side ambiguity
		// should eventually be handled: refuse, rather than choose silently.
		var boundQuery = A.Fake<IGlobalStreamQuery>();
		var replacementQuery = A.Fake<IGlobalStreamQuery>();

		var services = new ServiceCollection();
		_ = services.AddSingleton(replacementQuery);
		_ = services.AddSingleton(
			new InlineProjectionSource("test-identity", A.Fake<ISubscriptionCheckpointStore>(), boundQuery));

		using var provider = services.BuildServiceProvider();

		_ = Should.Throw<InvalidOperationException>(
			() => InlineProjectionCoordinator.ResolveCheckpoints(provider));
	}
}
