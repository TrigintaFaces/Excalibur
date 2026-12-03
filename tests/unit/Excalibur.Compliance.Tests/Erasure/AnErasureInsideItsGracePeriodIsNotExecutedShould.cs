// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Compliance.Erasure;

namespace Excalibur.Compliance.Tests.Erasure;

/// <summary>
/// <see cref="IErasureExecutor.ExecuteAsync"/> is the manual trigger a serverless host or an operator endpoint
/// calls. Calling it right after a request is filed must not destroy keys while the request can still be
/// cancelled.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Compliance")]
public sealed class AnErasureInsideItsGracePeriodIsNotExecutedShould
{
	/// <summary>
	/// SAFETY. Execute immediately after filing under the shipped grace defaults: nothing is destroyed, the
	/// request stays Scheduled, and a later cancellation still succeeds.
	/// </summary>
	[Fact]
	public async Task Refuse_to_destroy_keys_and_leave_the_request_cancellable()
	{
		var admin = KeyDestructionFakes.AdminThatReportsAGenerationForEveryKey();
		var harness = new ErasureLifecycleHarness(
			admin,
			KeyDestructionFakes.ProviderThatReportsDestruction(),
			erasureOptions: new ErasureOptions
			{
				// The shipped grace defaults, stated rather than inherited, so the arm names its premise.
				MinimumGracePeriod = TimeSpan.FromHours(1),
				DefaultGracePeriod = TimeSpan.FromHours(72),
				KeyShredOnlyErasure = true,
				Retention = new ErasureRetentionOptions { SigningKey = new byte[32] },
			});

		var (requestId, _, result) = await harness.SubmitAndExecuteAsync("subject-inside-grace");

		result.Success.ShouldBeFalse("a request inside its grace period must not be executed");
		A.CallTo(() => admin.DeleteKeyAsync(A<string>._, A<int>._, A<CancellationToken>._))
			.MustNotHaveHappened();
		(await harness.StatusOfAsync(requestId)).ShouldBe(ErasureRequestStatus.Scheduled);

		var cancelled = await harness.Service.CancelErasureAsync(
			requestId, "data subject withdrew the request", "test", CancellationToken.None);
		cancelled.ShouldBeTrue("the grace period exists so that this cancellation can still succeed");
	}

	/// <summary>
	/// LIVENESS. The same executor still destroys keys when the deployment's grace period is zero, so the
	/// refusal above is the grace period speaking and not an executor that refuses everything.
	/// </summary>
	[Fact]
	public async Task Still_execute_a_request_whose_grace_period_has_elapsed()
	{
		var admin = KeyDestructionFakes.AdminThatReportsAGenerationForEveryKey();
		var harness = new ErasureLifecycleHarness(admin, KeyDestructionFakes.ProviderThatReportsDestruction());

		var (requestId, _, _) = await harness.SubmitAndExecuteAsync("subject-past-grace");

		A.CallTo(() => admin.DeleteKeyAsync(A<string>._, A<int>._, A<CancellationToken>._))
			.MustHaveHappened();
		(await harness.StatusOfAsync(requestId)).ShouldNotBe(ErasureRequestStatus.Scheduled);
	}
}
