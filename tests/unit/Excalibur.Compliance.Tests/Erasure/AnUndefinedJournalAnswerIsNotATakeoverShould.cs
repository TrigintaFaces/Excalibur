// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Compliance;

using FakeItEasy;

namespace Excalibur.Compliance.Tests.Erasure;

/// <summary>
/// A key journal write has two defined answers. A store that gives neither has not said another instance
/// took the request, and the run must not report that it did.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Compliance")]
public sealed class AnUndefinedJournalAnswerIsNotATakeoverShould
{
	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task NotReportTheRunAsSuperseded(bool onTheDestructionRecord)
	{
		var admin = KeyDestructionFakes.AdminThatReportsAGenerationForEveryKey();
		A.CallTo(() => admin.DeleteKeyAsync(A<string>._, A<int>._, A<CancellationToken>._))
			.Returns(Task.FromResult(KeyDestructionOutcome.CompletedAt(DateTimeOffset.UtcNow)));

		var harness = new ErasureLifecycleHarness(
			admin,
			KeyDestructionFakes.ProviderThatReportsDestruction(),
			decorateStore: store =>
			{
				var undefined = A.Fake<IErasureStore>(options => options.Wrapping(store));

				if (onTheDestructionRecord)
				{
					A.CallTo(() => undefined.RecordKeyDestroyedAsync(
							A<Guid>._, A<string>._, A<string>._, A<string>._, A<CancellationToken>._))
						.Returns(ErasureJournalWriteOutcome.NotDetermined);
				}
				else
				{
					A.CallTo(() => undefined.RecordHandleOutcomeAsync(
							A<Guid>._, A<ErasureHandleOutcome>._, A<string>._, A<CancellationToken>._))
						.Returns(ErasureJournalWriteOutcome.NotDetermined);
				}

				return undefined;
			});

		var (_, _, result) = await harness.SubmitAndExecuteAsync("subject-undefined-journal-answer");

		result.Outcome.ShouldNotBe(
			ErasureExecutionOutcome.Superseded,
			"the store answered neither Applied nor ClaimLost. Nobody took this request over, and reporting a "
			+ "takeover would leave the scheduler waiting for an instance that does not exist.");
		result.Success.ShouldBeFalse();
	}

	/// <summary>The twin: a store that DOES answer ClaimLost ends the run superseded.</summary>
	[Fact]
	public async Task ReportTheRunAsSupersededWhenTheStoreSaysTheClaimWasLost()
	{
		var admin = KeyDestructionFakes.AdminThatReportsAGenerationForEveryKey();
		A.CallTo(() => admin.DeleteKeyAsync(A<string>._, A<int>._, A<CancellationToken>._))
			.Returns(Task.FromResult(KeyDestructionOutcome.CompletedAt(DateTimeOffset.UtcNow)));

		var harness = new ErasureLifecycleHarness(
			admin,
			KeyDestructionFakes.ProviderThatReportsDestruction(),
			decorateStore: store =>
			{
				var lost = A.Fake<IErasureStore>(options => options.Wrapping(store));
				A.CallTo(() => lost.RecordKeyDestroyedAsync(
						A<Guid>._, A<string>._, A<string>._, A<string>._, A<CancellationToken>._))
					.Returns(ErasureJournalWriteOutcome.ClaimLost);
				return lost;
			});

		var (_, _, result) = await harness.SubmitAndExecuteAsync("subject-claim-lost-journal-answer");

		result.Outcome.ShouldBe(ErasureExecutionOutcome.Superseded);
	}
}
