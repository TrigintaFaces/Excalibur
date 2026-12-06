// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Options.Resilience;
using Excalibur.Dispatch.Resilience;

using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Dispatch.Tests.Messaging.Resilience;

/// <summary>
/// A fault raised while the caller is cancelling is not counted against the circuit, whatever type it
/// arrives as — so stopping a host cannot open a breaker, and cannot carry an open breaker into the
/// next start.
/// </summary>
/// <remarks>
/// <para>
/// <b>The defect, and why a type test did not close it.</b> The breaker excluded cancellations by TYPE:
/// a fault counted unless it was an <see cref="OperationCanceledException"/>. But a cancellation does
/// not reliably arrive as one. Measured on <c>Microsoft.Data.SqlClient</c>, a command cancelled
/// mid-flight surfaces as an ordinary provider error carrying the server's attention response — no
/// cancellation type anywhere in it. Such a fault passed the type test and was recorded as a delivery
/// failure, so a shutdown that interrupted several in-flight operations counted several failures and
/// could open the circuit on nothing but a clean stop. The breaker's state is per-process, so the next
/// operation after a restart meets an open circuit opened by the shutdown that preceded it.
/// </para>
/// <para>
/// Asking whether the CALLER cancelled closes the hole for every provider at once, and needs no
/// knowledge of any provider's fault taxonomy.
/// </para>
/// <para>
/// <b>RED by construction, and MEASURED rather than asserted.</b> Dropping the
/// <c>cancellationToken.IsCancellationRequested</c> test from
/// <c>CircuitBreakerPolicy.ShouldHandleException</c> reddens EXACTLY ONE arm —
/// <see cref="NotOpen_WhenAProviderFaultCarryingNoCancellationTypeArrivesWhileCancelling"/> — which is
/// the arm that binds the token test and the only one that can. The two liveness arms stay green under
/// it, correctly: a breaker that records everything still opens. They fail instead against the cheapest
/// way to pass the safety arms — a breaker that records nothing, or one that latches its suppression
/// after the first cancelled call.
/// </para>
/// <para>
/// <see cref="NotOpen_WhenTheFaultIsACancellationWhoseOwnTokenIsUnset"/> also stays green under that
/// mutant, and the arm says so itself rather than being counted as proof it is not: the pre-existing
/// <c>exception is not OperationCanceledException</c> denylist already excludes it by type, so that arm
/// locks the TYPE exclusion and not the token test. Its own mutant is named on the arm.
/// </para>
/// </remarks>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait("Component", "Dispatch.Core")]
public sealed class CircuitBreakerDoesNotCountAHostShutdownAsAFailureShould
{
	private const int Threshold = 2;

	// ---- LIVENESS: a real failure must still open the circuit ----

	[Fact]
	public async Task Open_OnRealFailures_SoTheSafetyArmsBelowAreNotVacuous()
	{
		// The control. Both safety arms assert the circuit did NOT open, and a breaker that never opens
		// satisfies them while measuring nothing.
		var sut = CreateSut();

		await RaiseFaultsAsync(sut, times: Threshold, fault: null, CancellationToken.None).ConfigureAwait(false);

		sut.State.ShouldBe(
			CircuitState.Open,
			"a breaker that cannot open makes every 'did not open' assertion in this suite meaningless");
	}

	[Fact]
	public async Task StillOpen_OnRealFailuresAfterAShutdownBurst_SoTheSuppressionDoesNotLATCH()
	{
		// The second liveness arm, and the one that catches the over-suppressing fix: asking the token is a
		// PER-CALL question. A breaker that remembered "we were cancelling" would pass the safety arms and
		// then never protect anything again.
		var sut = CreateSut();
		using var stopping = new CancellationTokenSource();
		await stopping.CancelAsync().ConfigureAwait(false);

		await RaiseFaultsAsync(sut, times: Threshold * 3, fault: null, stopping.Token).ConfigureAwait(false);
		await RaiseFaultsAsync(sut, times: Threshold, fault: null, CancellationToken.None).ConfigureAwait(false);

		sut.State.ShouldBe(
			CircuitState.Open,
			"the shutdown burst must not disable the breaker: a real failure after it still counts, or the "
			+ "circuit protects nothing for the rest of the process");
	}

	// ---- SAFETY: a shutdown must not count ----

	[Fact]
	public async Task NotOpen_WhenAProviderFaultCarryingNoCancellationTypeArrivesWhileCancelling()
	{
		// The shape the type test could not see, and the one measured in a real client.
		var sut = CreateSut();
		using var stopping = new CancellationTokenSource();
		await stopping.CancelAsync().ConfigureAwait(false);

		await RaiseFaultsAsync(sut, times: Threshold * 3, fault: null, stopping.Token).ConfigureAwait(false);

		sut.State.ShouldBe(
			CircuitState.Closed,
			"the caller was cancelling, so these faults are a host stopping rather than a transport failing. "
			+ "Counting them opens the circuit on a clean shutdown -- and the state outlives the shutdown");
		sut.ConsecutiveFailures.ShouldBe(0, "nothing was attributed to the transport");
	}

	/// <summary>
	/// An <see cref="OperationCanceledException"/> carrying <see cref="CancellationToken.None"/> — the other
	/// measured shape — is not counted either.
	/// </summary>
	/// <remarks>
	/// This arm locks the pre-existing TYPE exclusion, not the caller-token test, and that distinction is
	/// recorded because it was measured: the arm stays GREEN when the token test is deleted, because
	/// <c>exception is not OperationCanceledException</c> already catches it. Its own mutant is removing
	/// THAT line. Read as proof of the token test it would be vacuous, which is why it is labelled here
	/// rather than counted among the arms that bind the fix.
	/// </remarks>
	[Fact]
	public async Task NotOpen_WhenTheFaultIsACancellationWhoseOwnTokenIsUnset()
	{
		var sut = CreateSut();
		using var stopping = new CancellationTokenSource();
		await stopping.CancelAsync().ConfigureAwait(false);

		await RaiseFaultsAsync(
			sut, times: Threshold * 3, fault: static () => new OperationCanceledException(), stopping.Token)
			.ConfigureAwait(false);

		sut.State.ShouldBe(CircuitState.Closed);
		sut.ConsecutiveFailures.ShouldBe(0);
	}

	/// <summary>
	/// Drives the guarded operation to fault <paramref name="times"/> times, swallowing both the fault
	/// itself and the open-circuit refusal that follows once the breaker has tripped.
	/// </summary>
	private static async Task RaiseFaultsAsync(
		CircuitBreakerPolicy sut,
		int times,
		Func<Exception>? fault,
		CancellationToken cancellationToken)
	{
		fault ??= static () => new InvalidOperationException("Probe: a provider fault.");

		for (var i = 0; i < times; i++)
		{
			try
			{
				_ = await sut.ExecuteAsync<bool>(_ => throw fault(), cancellationToken).ConfigureAwait(false);
			}
			catch (Exception)
			{
				// The fault, or CircuitBreakerOpenException once the circuit has opened. Which one arrived is
				// not the property under test; the breaker's resulting STATE is.
			}
		}
	}

	private static CircuitBreakerPolicy CreateSut() =>
		new(
			new CircuitBreakerOptions
			{
				ConsecutiveFailureThreshold = Threshold,
				BreakDuration = TimeSpan.FromMinutes(5),
			},
			name: "shutdown-probe-circuit",
			logger: NullLogger<CircuitBreakerPolicy>.Instance);
}
