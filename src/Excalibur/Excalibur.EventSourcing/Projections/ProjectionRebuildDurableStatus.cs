// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.EventSourcing.Subscriptions;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Excalibur.EventSourcing.Projections;

/// <summary>Reads an in-place rebuild's status from its durable progress record.</summary>
internal static class ProjectionRebuildDurableStatus
{
	/// <summary>
	/// Reads the durable progress of an unfinished in-place rebuild of this projection's destination, or
	/// <see langword="null"/> when none is recorded or the composition cannot record one.
	/// </summary>
	internal static async Task<ProjectionRebuildStatus?> ReadAsync<TProjection>(IServiceProvider root, CancellationToken cancellationToken)
		where TProjection : class
	{
		await using var scope = root.CreateAsyncScope();
		var services = scope.ServiceProvider;
		if (services.GetService(typeof(IProjectionStore<TProjection>)) is not IProjectionStore<TProjection> store
			|| PositionedProjectionWriter<TProjection>.Resolve(store) is null
			|| services.GetService<ISubscriptionCheckpointStore>() is null
			|| services.GetService<IOptions<GlobalStreamProjectionOptions>>() is null)
		{
			return null;
		}

		var mode = services.GetService<IProjectionRegistry>()?.GetRegistration(typeof(TProjection))?.Mode ?? ProjectionMode.Async;
		var (checkpoints, liveName) = ProjectionRebuildService.ResolveCheckpoints(services, mode);
		string destinationScope;
		try
		{
			(_, destinationScope) = await ProjectionRebuildService.ReadDestinationAsync(services, store, cancellationToken).ConfigureAwait(false);
		}
		catch (InvalidOperationException)
		{
			// A store that declares no destination identity or tenant boundary cannot hold durable progress.
			return null;
		}
		var key = ProjectionRebuildProgress.Key(typeof(TProjection), destinationScope);
		var member = (await checkpoints.ReadSubscriptionAsync(ProjectionRebuildService.ProgressSubscriptionName(liveName), cancellationToken)
			.ConfigureAwait(false)).Members.FirstOrDefault(m => m.ProjectionKey == key);
		if (member is null)
		{
			return null;
		}

		var head = ProjectionRebuildService.ResolveQuery(services, mode) is { } query
			? await ProjectionRebuildService.ReadHeadAsync(services, query, cancellationToken).ConfigureAwait(false)
			: 0;
		var progress = head <= 0 ? 0 : (int)Math.Min(99, (member.Position ?? 0) * 100 / head);
		return new ProjectionRebuildStatus(typeof(TProjection).Name, ProjectionRebuildState.Rebuilding, progress, LastRebuiltAt: null);
	}

}
