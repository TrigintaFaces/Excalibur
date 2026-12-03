// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.AuditLogging;
using Excalibur.Compliance;

namespace Excalibur.Dispatch.Integration.Tests.Compliance;

/// <summary>
/// Adds, to <see cref="AuditLiveLogVerificationArms"/>, the arm that holds a verification between two of its
/// own statements. It needs an engine on which a reader does not wait for a writer, because only there can a
/// verification observe an append that has taken its position and not committed.
/// </summary>
public abstract class AuditHeldVerificationArms : AuditLiveLogVerificationArms
{
	/// <summary>Creates an instance whose reads pass through the statement gate. Used only to verify.</summary>
	protected abstract IAuditStore CreateGatedVerifier(IAuditIntegrityStrategy integrity);

	/// <summary>
	/// Turns a committed record back into an append that has taken its position and not committed: the
	/// record is removed and re-inserted, byte for byte, inside a transaction the returned handle commits.
	/// </summary>
	protected abstract Task<IAsyncDisposable> ReopenAsInFlightAsync(string eventId);

	/// <summary>
	/// As <see cref="ReopenAsInFlightAsync(string)"/>, and the open transaction also holds the turn on the
	/// record's chain, exactly as an instance part-way through an append does.
	/// </summary>
	protected abstract Task<IAsyncDisposable> ReopenAsInFlightHoldingItsChainAsync(
		string eventId, string tenantId, string application);

	/// <summary>Commits the append <see cref="ReopenAsInFlightAsync"/> left in flight.</summary>
	protected abstract Task CommitInFlightAsync(IAsyncDisposable inFlight);

	/// <summary>Closes the gate: the next gated statement waits at it.</summary>
	protected abstract Task CloseGateAsync();

	/// <summary>Waits until a gated statement is waiting, or the verification has finished.</summary>
	/// <returns><see langword="true"/> when a statement is waiting at the gate.</returns>
	protected abstract Task<bool> WaitForAStatementAtTheGateAsync(Task verification);

	/// <summary>Lets exactly the waiting statement through and closes the gate behind it.</summary>
	protected abstract Task LetOneStatementThroughAsync();

	/// <summary>Opens the gate for good.</summary>
	protected abstract Task OpenGateAsync();

	/// <summary>
	/// An append arrives at a chain while another instance's append to it is in flight. It waits its turn,
	/// then finds the chain has grown, and joins it after the record that got there first.
	/// </summary>
	[Fact]
	public async Task Verify_clean_when_an_append_arrives_while_another_is_in_flight_on_its_chain()
	{
		var writer = CreateInstance(AuditIntegrityTestStrategy.Create());
		var arrivingInstance = CreateInstance(AuditIntegrityTestStrategy.Create());

		_ = await writer.StoreAsync(NewEvent(TenantA, "turn"), CancellationToken.None).ConfigureAwait(false);
		var inFlightId = (await writer.StoreAsync(NewEvent(TenantA, "turn"), CancellationToken.None).ConfigureAwait(false)).EventId;

		string arrivedId;
		var inFlight = await ReopenAsInFlightHoldingItsChainAsync(inFlightId, TenantA, "turn").ConfigureAwait(false);
		await using (inFlight.ConfigureAwait(false))
		{
			// This append read the chain's head before the in-flight record was visible, and signed over it.
			var arriving = arrivingInstance.StoreAsync(NewEvent(TenantA, "turn"), CancellationToken.None);
			await WaitUntilAsync(IsAnAppendWaitingForItsChainAsync).ConfigureAwait(false);
			arriving.IsCompleted.ShouldBeFalse("an append must wait while another holds the turn on its chain");

			await CommitInFlightAsync(inFlight).ConfigureAwait(false);
			arrivedId = (await arriving.WaitAsync(Bound).ConfigureAwait(false)).EventId;
		}

		var result = await VerifyUntilNowAsync(writer).ConfigureAwait(false);
		result.Outcome.ShouldBe(AuditIntegrityOutcome.Verified, Describe(result));
		result.EventsVerified.ShouldBe(3L);

		var order = await EventIdsInWriteOrderAsync(TenantA).ConfigureAwait(false);
		order[1].ShouldBe(inFlightId);
		order[2].ShouldBe(arrivedId);
	}

	/// <summary>
	/// A verification is held at each of its statements in turn while an append that had taken its position
	/// commits and a further record is appended behind it. Whichever statement it was held at, the log it
	/// read was untampered, and it says so.
	/// </summary>
	[Theory]
	[InlineData(1)]
	[InlineData(2)]
	[InlineData(3)]
	[InlineData(4)]
	public async Task Verify_clean_when_an_append_completes_between_two_of_its_statements(int heldAtStatement)
	{
		var writer = CreateInstance(AuditIntegrityTestStrategy.Create());
		var gated = CreateGatedVerifier(AuditIntegrityTestStrategy.Create());

		_ = await writer.StoreAsync(NewEvent(TenantA, "live"), CancellationToken.None).ConfigureAwait(false);
		var inFlightId = (await writer.StoreAsync(NewEvent(TenantA, "live"), CancellationToken.None).ConfigureAwait(false)).EventId;

		// Tenant A's second record has its position and is not committed; tenant B then commits a record
		// at a later position. This is two instances mid-append, seen from outside.
		var inFlight = await ReopenAsInFlightAsync(inFlightId).ConfigureAwait(false);
		await using (inFlight.ConfigureAwait(false))
		{
			_ = await writer.StoreAsync(NewEvent(TenantB, "live"), CancellationToken.None).ConfigureAwait(false);

			await CloseGateAsync().ConfigureAwait(false);
			var verification = VerifyUntilNowAsync(gated);

			for (var statement = 1; statement < heldAtStatement; statement++)
			{
				if (!await WaitForAStatementAtTheGateAsync(verification).ConfigureAwait(false))
				{
					break;
				}

				await LetOneStatementThroughAsync().ConfigureAwait(false);
			}

			_ = await WaitForAStatementAtTheGateAsync(verification).ConfigureAwait(false);

			// While the verification is held: the in-flight append commits, and its chain grows past it.
			var committedAt = DateTimeOffset.UtcNow;
			await CommitInFlightAsync(inFlight).ConfigureAwait(false);
			var appended = await writer.StoreAsync(NewEvent(TenantA, "live"), CancellationToken.None).ConfigureAwait(false);

			await OpenGateAsync().ConfigureAwait(false);
			var result = await verification.WaitAsync(Bound).ConfigureAwait(false);

			result.Outcome.ShouldBe(
				AuditIntegrityOutcome.Verified,
				"held at statement " + heldAtStatement + ": an append completed while the verification ran, "
				+ "and nothing was tampered with. " + Describe(result));

			// It says what it covered: it began before the append committed, and the record appended
			// behind that one lies beyond the last position it examined.
			result.CoveredAsOf.ShouldNotBeNull();
			result.CoveredAsOf!.Value.ShouldBeLessThanOrEqualTo(committedAt);
			result.LastSequenceNumber.ShouldNotBeNull();
			appended.SequenceNumber.ShouldBeGreaterThan(result.LastSequenceNumber!.Value);
		}

		// Once everything has committed, the whole log verifies and the count says all four were examined.
		var settled = await VerifyUntilNowAsync(writer).ConfigureAwait(false);
		settled.Outcome.ShouldBe(AuditIntegrityOutcome.Verified, Describe(settled));
		settled.EventsVerified.ShouldBe(4L);
	}
}
