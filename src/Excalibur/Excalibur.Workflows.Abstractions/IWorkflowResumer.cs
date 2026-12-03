// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Workflows;

/// <summary>
/// Runs the episodes of workflow instances that are due. The hosted pump calls it on a timer; a serverless
/// host calls it from its own timer trigger.
/// </summary>
public interface IWorkflowResumer
{
	/// <summary>Claims up to <paramref name="max"/> due instances and runs one episode of each.</summary>
	/// <param name="max">The number of episodes to run concurrently.</param>
	/// <param name="cancellationToken">A token to observe for cancellation.</param>
	/// <returns>The number of episodes run.</returns>
	ValueTask<int> ResumeDueAsync(int max, CancellationToken cancellationToken);
}
