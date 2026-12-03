// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

using Excalibur.Compliance;

namespace Excalibur.Compliance.Tests.Erasure;

/// <summary>
/// Lets an arm that is about the ledger, and not about custody, present the claim every ledger write requires.
/// </summary>
/// <remarks>
/// The claim is taken the way an executor takes it, through the store's own claim member, once per request, and
/// with a zero duration: an already-lapsed claim still holds the request until somebody else takes it, so the arm's
/// writes apply and a later pass of the system under test can still claim the request for itself.
/// </remarks>
internal static class ErasureStoreTestClaims
{
	private static readonly ConditionalWeakTable<IErasureStore, ConcurrentDictionary<Guid, string>> Held = new();

	/// <summary>Claims the request on first use and returns that same identity afterwards.</summary>
	public static async Task<string> HeldClaimAsync(this IErasureStore store, Guid requestId)
	{
		var claims = Held.GetOrCreateValue(store);

		if (claims.TryGetValue(requestId, out var held))
		{
			return held;
		}

		var status = await store.GetStatusAsync(requestId, CancellationToken.None)
			?? throw new InvalidOperationException($"The arm asked for a claim on request '{requestId}', which is not on file.");
		var claim = await store.ClaimForExecutionAsync(requestId, status.Status, TimeSpan.Zero, CancellationToken.None);

		claim.Outcome.ShouldBe(
			ErasureClaimOutcome.Granted, "the arm could not take the claim its ledger writes have to present.");

		return claims[requestId] = claim.ClaimIdentity.ShouldNotBeNull();
	}
}
