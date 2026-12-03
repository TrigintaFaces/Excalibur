// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.EventSourcing;
using Excalibur.Testing;
using Excalibur.Testing.Conformance;

namespace Excalibur.Testing.Conformance.Tests.Testing.Conformance;

/// <summary>
/// The workflow kit certifies a workflow JOURNAL, and a journal has to be replayable. A store that cannot be
/// replayed is refused by the kit, by name, before any scenario runs.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Testing")]
public sealed class WorkflowKitJournalPreconditionShould
{
	/// <summary>
	/// RED input: letting the scenario start, so the engine throws NotSupportedException from inside the act and
	/// an arm named for exactly-once reads as a failed exactly-once assertion that never ran.
	/// </summary>
	[Theory]
	[InlineData(0)]
	[InlineData(1)]
	[InlineData(2)]
	public async Task RefuseAStoreThatCannotBeReplayedBeforeAnyScenarioRuns(int arm)
	{
		var probe = new Probe();

		var refusal = await Should.ThrowAsync<TestFixtureAssertionException>(() => arm switch
		{
			0 => probe.CrashMidStep_ResumesFromLastCompletedStep_ExactlyOnce(),
			1 => probe.DuplicateDelivery_AppliesEachActivityExactlyOnce(),
			_ => probe.DelayedRestart_ResumesAndCompletesExactlyOnce(),
		});

		refusal.Message.ShouldContain(nameof(IEventStoreStreamReader));
		probe.Store.ReceivedAppends.ShouldBe(0, "nothing may be written to a store the kit has just refused");
	}

	private sealed class Probe : WorkflowConformanceTestKit
	{
		internal UnreplayableStore Store { get; } = new();

		protected override IEventStore CreateEventStore() => Store.Fake;
	}

	private sealed class UnreplayableStore
	{
		internal UnreplayableStore()
		{
			Fake = A.Fake<IEventStore>();
			_ = A.CallTo(() => Fake.GetService(A<Type>._)).Returns(null);
			_ = A.CallTo(Fake).Where(call => call.Method.Name == nameof(IEventStore.AppendAsync)).Invokes(() => ReceivedAppends++);
		}

		internal IEventStore Fake { get; }

		internal int ReceivedAppends { get; private set; }
	}
}
