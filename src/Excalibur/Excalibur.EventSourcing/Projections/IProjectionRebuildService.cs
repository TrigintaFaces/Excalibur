// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;

namespace Excalibur.EventSourcing.Projections;

/// <summary>
/// Provides projection rebuilding capabilities for replaying events and
/// regenerating projection state from scratch.
/// </summary>
/// <remarks>
/// <para>
/// Projection rebuilding is necessary when:
/// <list type="bullet">
/// <item>A projection's event handlers have been modified</item>
/// <item>A projection has become corrupted</item>
/// <item>A new projection type is introduced for existing events</item>
/// </list>
/// </para>
/// <para>
/// The rebuild process replays all events through the projection handlers,
/// replacing the existing projection state. Use <see cref="GetStatusAsync"/>
/// or <see cref="GetAllStatusesAsync"/> to monitor progress.
/// </para>
/// </remarks>
public interface IProjectionRebuildService
{
	/// <summary>
	/// Rebuilds a projection by replaying all events through its handlers.
	/// </summary>
	/// <typeparam name="TProjection">The projection type to rebuild.</typeparam>
	/// <param name="cancellationToken">Cancellation token.</param>
	/// <returns>A task representing the asynchronous rebuild operation.</returns>
    /// <exception cref="NotSupportedException">
    /// The projection uses TransactionalInline. Global-stream rebuilding cannot preserve its event-transaction ownership.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// No global stream query is registered, or no projection is registered for <typeparamref name="TProjection"/>;
    /// another process holds this projection's rebuild lease; the lease was lost mid-run; or a page cannot be folded.
    /// The rebuild never returns normally without having rebuilt; the status also reports Failed.
    /// </exception>
	/// <remarks>
	/// <para>
	/// For a projection registered through <c>AddProjection</c> or <c>AddImmutableProjection</c> over a store that
	/// records positions, the rebuild clears the destination, folds the stream through the projection's apply path
	/// and checkpoints its progress after every page in the subscription checkpoint store. A call after an
	/// interruption resumes from the last checkpoint and produces the rows an uninterrupted rebuild produces. When a
	/// leader-election factory is registered, one process at a time holds the rebuild of a projection.
	/// </para>
	/// <para>
	/// Rebuilding writes the rebuilt read model through <c>IProjectionStore</c>, which serializes
	/// <typeparamref name="TProjection"/> reflectively, and the rebuild path does not consult the
	/// source-generated projection-store capability. A trimmed or Native AOT host therefore cannot perform
	/// a rebuild: run it from a host that permits reflection while the trimmed host serves reads.
	/// </para>
	/// </remarks>
	[RequiresUnreferencedCode(
		"Rebuilding re-folds the event stream and persists the result through IProjectionStore, which "
		+ "serializes the projection type reflectively; the rebuild path does not consult the source-generated "
		+ "projection-store capability. Run rebuilds from a host that permits reflection.")]
	[RequiresDynamicCode(
		"Rebuilding re-folds the event stream and persists the result through IProjectionStore, which "
		+ "serializes the projection type reflectively; the rebuild path does not consult the source-generated "
		+ "projection-store capability. Run rebuilds from a host that permits reflection.")]
	Task RebuildAsync<TProjection>(CancellationToken cancellationToken)
		where TProjection : class;

	/// <summary>
	/// Gets the current rebuild status for a specific projection type.
	/// </summary>
	/// <typeparam name="TProjection">The projection type to query.</typeparam>
	/// <param name="cancellationToken">Cancellation token.</param>
	/// <returns>The rebuild status for the specified projection, or a status with
	/// <see cref="ProjectionRebuildState.Idle"/> if no rebuild has been initiated for this type.</returns>
	/// <remarks>
	/// A rebuild running or failed in this process is reported as such. Otherwise an unfinished in-place rebuild
	/// whose progress is recorded in the subscription checkpoint store is reported as
	/// <see cref="ProjectionRebuildState.Rebuilding"/>, with the checkpointed share of the stream, whichever
	/// process started it; the next <see cref="RebuildAsync{TProjection}"/> resumes it.
	/// </remarks>
	Task<ProjectionRebuildStatus> GetStatusAsync<TProjection>(CancellationToken cancellationToken)
		where TProjection : class;

	/// <summary>
	/// Gets the current rebuild status for all projections that have been rebuilt
	/// or are currently rebuilding.
	/// </summary>
	/// <param name="cancellationToken">Cancellation token.</param>
	/// <returns>A read-only collection of rebuild statuses. Empty if no rebuilds have been initiated.</returns>
	Task<IReadOnlyList<ProjectionRebuildStatus>> GetAllStatusesAsync(CancellationToken cancellationToken);
}
