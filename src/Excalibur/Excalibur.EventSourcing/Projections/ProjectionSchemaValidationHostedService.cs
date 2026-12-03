// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Excalibur.EventSourcing.Projections;

/// <summary>
/// Checks, once at host start-up, that every registered relational projection table carries the position
/// column, so a table provisioned before that column existed stops the host with the remedy instead of
/// failing every projection write with the provider's own missing-column error.
/// </summary>
/// <remarks>
/// Three outcomes. A table with the column starts. A table without it throws, naming the table, the column
/// and the script that declares it. Anything undetermined starts and is reported at error level: a table
/// the catalog does not show, because no relational store creates its own table and one created by a later
/// start-up step cannot be told apart here from one never provisioned; and a catalog query that fails,
/// because an unreachable database says nothing about the schema. Only a definite answer refuses, so the
/// check cannot stop a host that works. Cancellation of the host's own start still propagates.
/// </remarks>
internal sealed partial class ProjectionSchemaValidationHostedService(
	IServiceScopeFactory scopeFactory,
	IEnumerable<ProjectionSchemaProbeSource> sources,
	ILogger<ProjectionSchemaValidationHostedService> logger) : IHostedService
{
	public async Task StartAsync(CancellationToken cancellationToken)
	{
		// Stores are scoped, so they are resolved in a scope that lives only for this check.
		var scope = scopeFactory.CreateAsyncScope();
		await using (scope.ConfigureAwait(false))
		{
			foreach (var source in sources)
			{
				if (source.Resolve(scope.ServiceProvider) is not { } probe)
				{
					continue;
				}

				var requirement = probe.SchemaRequirement;
				ProjectionTableState state;
				try
				{
					state = await probe.ProbeSchemaAsync(cancellationToken).ConfigureAwait(false);
				}
#pragma warning disable CA1031 // Any failure to ask leaves the schema undetermined; only a definite answer may refuse.
				catch (Exception failure) when (failure is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
#pragma warning restore CA1031
				{
					// An unreachable database or an unreadable catalog says nothing about the schema, so the
					// host starts. Type and message only: an exception's text carries no connection string.
					LogProjectionTableUnchecked(
						requirement.Table, failure.GetType().Name, failure.Message,
						requirement.Column, requirement.Declaration, requirement.Script);
					continue;
				}

				if (state == ProjectionTableState.PositionColumnMissing)
				{
					throw new InvalidOperationException(
						$"Projection table {requirement.Table} exists but has no {requirement.Column} column, which "
						+ "every projection read and write binds. The table was created before that column was "
						+ $"introduced. Add the column exactly as {requirement.Script} declares it "
						+ $"({requirement.Declaration}) and backfill each row with the position you can justify, or "
						+ "rebuild those projections, then restart.");
				}

				if (state == ProjectionTableState.TableAbsent)
				{
					LogProjectionTableAbsent(requirement.Table, requirement.Script, requirement.Column, requirement.Declaration);
				}
			}
		}
	}

	public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

	[LoggerMessage(LogLevel.Error,
		"Projection table {Table} was not found at start-up, so its schema was not verified. If a later start-up "
		+ "step creates it, no action is needed; otherwise create it from {Script}. Projection reads and writes "
		+ "fail until the table exists with its {Column} column ({Declaration}).")]
	private partial void LogProjectionTableAbsent(string table, string script, string column, string declaration);

	[LoggerMessage(LogLevel.Error,
		"Projection table {Table} could not be checked at start-up ({ErrorType}: {ErrorMessage}), so its schema was "
		+ "not verified. It must carry the {Column} column ({Declaration}); if it does not, add the column exactly as "
		+ "{Script} declares it and backfill each row with the position you can justify, or rebuild those projections.")]
	private partial void LogProjectionTableUnchecked(
		string table, string errorType, string errorMessage, string column, string declaration, string script);
}

/// <summary>Registers the start-up check for one relational projection store.</summary>
internal static class ProjectionSchemaValidationRegistration
{
	/// <summary>
	/// Adds the start-up schema check for <typeparamref name="TProjection"/>'s registered store. Called by
	/// each relational provider's own registration; the hosted service is added once.
	/// </summary>
	/// <typeparam name="TProjection">The projection type whose store is checked.</typeparam>
	/// <param name="services">The service collection.</param>
	/// <returns>The service collection for chaining.</returns>
	internal static IServiceCollection AddProjectionSchemaValidation<TProjection>(this IServiceCollection services)
		where TProjection : class
	{
		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IHostedService, ProjectionSchemaValidationHostedService>());

		// Asked through GetService rather than a cast, so a decorator that forwards capabilities is probed
		// and a replacement store that offers no probe is skipped.
		services.AddSingleton(new ProjectionSchemaProbeSource(static provider =>
			provider.GetService<IProjectionStore<TProjection>>()?.GetService(typeof(IProjectionSchemaProbe))
				as IProjectionSchemaProbe));

		return services;
	}
}
