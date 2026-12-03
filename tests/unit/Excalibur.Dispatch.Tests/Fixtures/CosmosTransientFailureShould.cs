// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Net;

using Microsoft.Azure.Cosmos;

using Tests.Shared.Fixtures;

namespace Excalibur.Dispatch.Tests.Fixtures;

/// <summary>
/// Locks the shared Cosmos transient-failure policy, and in particular that a 503 is retried.
/// </summary>
/// <remarks>
/// <para>
/// <b>These arms exist because the knowledge they assert used to be unreachable.</b> The correct predicate
/// was a <c>private static</c> member of one fixture, so eight other Cosmos fixtures had no 503 policy --
/// the knowledge existed in the tree and was structurally unavailable to the code that needed it. Making
/// it shared is the fix; these arms are what stops it silently narrowing again.
/// </para>
/// <para>
/// <b>What these arms do NOT establish, stated because the heading invites the wider reading.</b> They
/// bind the predicate and the backoff. They do not show that a COLD Cosmos container now initializes
/// successfully, and no arm here can: a warm emulator never answers 503, so a green against one says
/// nothing about the failing condition. That verification is owed and is not provided by this file.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
public sealed class CosmosTransientFailureShould
{
	/// <summary>
	/// SAFETY: a 503 is transient. This is the member the eight unwrapped fixtures lacked.
	/// </summary>
	/// <remarks>
	/// A cold emulator answers 503 "still starting" while it comes up. Every fixture set
	/// <c>WithThrottlingRetryOptions</c>, which reads like it covers startup and is a 429 policy -- so an
	/// author who set it had every reason to believe this was handled.
	/// </remarks>
	[Fact]
	public void TreatServiceUnavailableAsTransient() =>
		CosmosTransientFailure.IsTransient(Cosmos(HttpStatusCode.ServiceUnavailable)).ShouldBeTrue(
			"503 is what a cold Cosmos container answers while it is still starting, and it is the code "
			+ "WithThrottlingRetryOptions does NOT cover -- that policy is for 429. A fixture without this "
			+ "fails initialization, which fails the fixture, which fails every test in the class.");

	/// <summary>
	/// SAFETY: the other two retryable codes are still classified as such.
	/// </summary>
	[Theory]
	[InlineData(HttpStatusCode.RequestTimeout)]
	[InlineData(HttpStatusCode.TooManyRequests)]
	public void TreatTheOtherRetryableCodesAsTransient(HttpStatusCode status) =>
		CosmosTransientFailure.IsTransient(Cosmos(status)).ShouldBeTrue(
			"retained from the predicate this replaced rather than added. The throttling policy can be "
			+ "exhausted and then surface as a 429 here.");

	/// <summary>
	/// LIVENESS: a NON-transient failure is not retried.
	/// </summary>
	/// <remarks>
	/// Without this, every arm above is satisfied by a predicate that returns <see langword="true"/>
	/// unconditionally -- which would turn a genuine configuration error into a slow failure instead of a
	/// clear one, and would retry a 403 four times before reporting it.
	/// </remarks>
	[Theory]
	[InlineData(HttpStatusCode.Forbidden)]
	[InlineData(HttpStatusCode.NotFound)]
	[InlineData(HttpStatusCode.BadRequest)]
	public void NotTreatAPermanentFailureAsTransient(HttpStatusCode status) =>
		CosmosTransientFailure.IsTransient(Cosmos(status)).ShouldBeFalse(
			"a permanent failure must surface immediately. A predicate that said true to everything would "
			+ "pass every arm above and turn a clear configuration error into a slow one.");

	/// <summary>
	/// SAFETY: a wrapped transient failure is still transient.
	/// </summary>
	/// <remarks>
	/// The SDK and the HTTP stack both wrap, and the commonest cold-start shape arrives nested. A
	/// predicate inspecting only the outermost exception answers false for exactly the case it exists for.
	/// </remarks>
	[Fact]
	public void UnwrapToFindATransientInnerFailure() =>
		CosmosTransientFailure.IsTransient(
			new InvalidOperationException("wrapped", Cosmos(HttpStatusCode.ServiceUnavailable))).ShouldBeTrue(
			"the commonest cold-start shape arrives wrapped, so a predicate that reads only the outermost "
			+ "exception is blind to the case it was written for.");

	/// <summary>
	/// LIVENESS: the retry actually retries, and eventually returns the operation's result.
	/// </summary>
	/// <remarks>
	/// Asserts the ATTEMPT COUNT, not merely that it succeeded: a policy that swallowed the failure and
	/// returned a default would also "succeed", and a policy that never retried would fail on the first
	/// attempt. Only the count distinguishes all three.
	/// </remarks>
	[Fact]
	public async Task RetryATransientFailureAndReturnTheResult()
	{
		var attempts = 0;

		var result = await CosmosTransientFailure.ExecuteAsync(
			() =>
			{
				attempts++;
				return attempts < 3
					? throw Cosmos(HttpStatusCode.ServiceUnavailable)
					: Task.FromResult("ready");
			},
			maxAttempts: 4,
			initialDelay: TimeSpan.FromMilliseconds(1));

		attempts.ShouldBe(3, "it must actually have retried twice before succeeding.");
		result.ShouldBe("ready", "and it must return the operation's own result, not a default.");
	}

	/// <summary>
	/// SAFETY: a permanent failure is surfaced on the FIRST attempt, not after the full budget.
	/// </summary>
	[Fact]
	public async Task NotRetryAPermanentFailure()
	{
		var attempts = 0;

		_ = await Should.ThrowAsync<CosmosException>(
			() => CosmosTransientFailure.ExecuteAsync<string>(
				() =>
				{
					attempts++;
					throw Cosmos(HttpStatusCode.Forbidden);
				},
				maxAttempts: 4,
				initialDelay: TimeSpan.FromMilliseconds(1)));

		attempts.ShouldBe(
			1,
			"a permanent failure must surface immediately. Retrying it four times turns a clear error into "
			+ "a slow one and tells the reader nothing new on attempts two through four.");
	}

	private static CosmosException Cosmos(HttpStatusCode status) =>
		new(status.ToString(), status, subStatusCode: 0, activityId: "test", requestCharge: 0);
}
