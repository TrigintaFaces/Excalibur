// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Cdc.SqlServer;

namespace Excalibur.Cdc.Tests;

/// <summary>
/// A provider fault raised while the caller's token is cancelled is reported as that cancellation, so a
/// graceful shutdown reaches the handlers written for it instead of the ones written for a database fault.
/// </summary>
/// <remarks>
/// <para>
/// <b>WHAT WENT WRONG WITHOUT THIS.</b> Cancelling the token during a change-fetch does not raise a
/// cancellation from the SQL Server client: it raises a provider fault reading "A severe error occurred on
/// the current command", measured against a real Agent-enabled server. Three handlers in the processor and
/// the Postgres sibling all catch <see cref="OperationCanceledException"/> behind an
/// <c>IsCancellationRequested</c> guard precisely so a cancelled batch logs a quiet stop — and on this
/// path not one of them could fire. The safety code existed and was unreachable, and a consumer could not
/// write a single shutdown handler across the two providers.
/// </para>
/// <para>
/// <b>WHY THIS IS A UNIT ARM OVER A PREDICATE RATHER THAN THE WHOLE PATH.</b> Whether the client really
/// raises a provider fault on a cancelled read is a question only a real server can answer, and an
/// integration arm answers it. Whether we then REPORT that as a cancellation is a question about this
/// decision, and it can be answered with any exception type at all — so it is answered here, where it runs
/// in milliseconds and cannot be skipped for want of a container. Neither arm substitutes for the other:
/// this one cannot establish that the translation is wired into the fetch, and that one cannot establish
/// what the rule is.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
public sealed class ACancelledFetchIsReportedAsACancellationShould
{
	/// <summary>
	/// SAFETY: a provider fault during a cancelled operation is a cancellation.
	/// </summary>
	/// <remarks>
	/// RED-detecting mutants, MEASURED rather than reasoned. Dropping the <c>IsCancellationRequested</c>
	/// term reddens the LIVENESS arm below, NOT this one: a more permissive predicate still answers
	/// <see langword="true"/> here. What reddens THIS arm is the inverse -- hard-coding
	/// <see langword="false"/>, or narrowing the predicate to one client's exception type so an
	/// <see cref="InvalidOperationException"/> no longer qualifies.
	/// </para>
	/// <para>
	/// My first draft of this comment claimed the cancellation-term mutant reddens this arm. Running it
	/// showed otherwise. A guard has two sides, and the mutant that breaks one is not the mutant that
	/// breaks the other -- easy to get backwards while writing the arm that feels primary.
	/// </remarks>
	[Fact]
	public void TreatAProviderFaultDuringCancellationAsACancellation()
	{
		using var cts = new CancellationTokenSource();
		cts.Cancel();

		// Deliberately NOT a SqlException. The rule is about the TOKEN, not about one client's type or its
		// message text -- that text is localised, is part of no contract, and changes between versions.
		var providerFault = new InvalidOperationException("A severe error occurred on the current command.");

		CdcCancellationTranslation.IsCancellationInDisguise(providerFault, cts.Token).ShouldBeTrue(
			"the caller asked the operation to stop and it did not complete, so the outcome is a "
			+ "cancellation however the client chose to report it. Leaving it as a provider fault is what "
			+ "made every cancellation handler in the processor unreachable on this path.");
	}

	/// <summary>
	/// LIVENESS: a provider fault with no cancellation in play stays a provider fault.
	/// </summary>
	/// <remarks>
	/// Without this arm the safety arm is satisfied by a predicate that returns <see langword="true"/>
	/// unconditionally — which would relabel every genuine database failure as a graceful shutdown, so a
	/// broken connection string or a dropped server would log a quiet stop and the processor would exit
	/// looking like it had been asked to.
	/// </remarks>
	[Fact]
	public void LeaveAProviderFaultAloneWhenNothingWasCancelled()
	{
		var providerFault = new InvalidOperationException("A severe error occurred on the current command.");

		CdcCancellationTranslation
			.IsCancellationInDisguise(providerFault, CancellationToken.None)
			.ShouldBeFalse(
				"nothing was cancelled, so this is a real fault and must surface as one. Reporting it as a "
				+ "cancellation would turn a dropped database connection into a quiet shutdown.");
	}

	/// <summary>
	/// A cancellation is not wrapped in another cancellation.
	/// </summary>
	/// <remarks>
	/// The processors catch <c>OperationCanceledException</c> and then read the token from it. Wrapping an
	/// existing cancellation would bury that token one level deeper than they look, so the guard they
	/// already have would stop matching — a fix that broke the very handlers it exists to reach.
	/// </remarks>
	[Fact]
	public void LeaveAnExistingCancellationUnwrapped()
	{
		using var cts = new CancellationTokenSource();
		cts.Cancel();

		CdcCancellationTranslation
			.IsCancellationInDisguise(new OperationCanceledException(cts.Token), cts.Token)
			.ShouldBeFalse(
				"this is already the documented type. Wrapping it would nest the token and defeat the "
				+ "catch-with-guard shape every processor in this subsystem uses.");
	}
}
