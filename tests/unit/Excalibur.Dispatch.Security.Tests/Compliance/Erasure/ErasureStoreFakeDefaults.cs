// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Compliance;

namespace Excalibur.Dispatch.Security.Tests.Compliance.Erasure;

/// <summary>
/// Makes a faked erasure store accept the writes an executor makes around each key.
/// </summary>
/// <remarks>
/// A bare fake answers these with the enum's zero value, which is deliberately not an outcome, and the executor
/// reads anything but an applied write as a lost claim and stops. An arm that is not about custody says so once
/// here rather than leaving every key of its run refused.
/// </remarks>
internal static class ErasureStoreFakeDefaults
{
	public static void AcceptsKeyWrites(this IErasureStore store)
	{
		A.CallTo(() => store.StageKeyDestructionAsync(A<Guid>._, A<string>._, A<string>._, A<string>._, A<CancellationToken>._))
			.Returns(ErasureJournalWriteOutcome.Applied);
		A.CallTo(() => store.RecordKeyDestroyedAsync(A<Guid>._, A<string>._, A<string>._, A<string>._, A<CancellationToken>._))
			.Returns(ErasureJournalWriteOutcome.Applied);
		A.CallTo(() => store.RecordHandleOutcomeAsync(A<Guid>._, A<ErasureHandleOutcome>._, A<string>._, A<CancellationToken>._))
			.Returns(ErasureJournalWriteOutcome.Applied);
	}
}
