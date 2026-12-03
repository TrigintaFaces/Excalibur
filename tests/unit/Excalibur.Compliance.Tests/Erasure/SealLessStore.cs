// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using FakeItEasy;

namespace Excalibur.Compliance.Tests.Erasure;

/// <summary>
/// Makes a faked erasure store answer as one that presents no subject seal.
/// </summary>
/// <remarks>
/// A fake that wraps the in-memory store hands back the in-memory store itself when asked for the seal, so the
/// erasure service then stages and completes through that store directly and the fake's own hooks on those
/// two writes never run. An arm that exists to intercept the unsealed write says so by calling this: it
/// then exercises the path a store without the seal takes, which is the path the arm was written for.
/// </remarks>
internal static class SealLessStore
{
	/// <summary>Configures <paramref name="fake"/> to present no <see cref="IErasureSubjectSealStore"/>.</summary>
	public static IErasureStore HidingTheSubjectSeal(this IErasureStore fake)
	{
		A.CallTo(() => fake.GetService(typeof(IErasureSubjectSealStore))).Returns(null);
		return fake;
	}
}
