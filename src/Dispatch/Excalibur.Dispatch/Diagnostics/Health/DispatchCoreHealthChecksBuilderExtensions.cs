// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Configuration;
using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Serialization;

using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Provides extension methods to register Dispatch core health checks.</summary>
public static class DispatchCoreHealthChecksBuilderExtensions
{
	/// <summary>Adds the serialization health check.</summary>
	/// <param name="builder">The health checks builder.</param>
	/// <param name="name">The health check name.</param>
	/// <param name="failureStatus">Optional failure status.</param>
	/// <param name="tags">Optional tags for filtering.</param>
	/// <returns>The health checks builder for chaining.</returns>
	public static IHealthChecksBuilder AddSerializationHealthCheck(
		this IHealthChecksBuilder builder,
		string name = "serialization",
		HealthStatus? failureStatus = null,
		IEnumerable<string>? tags = null)
	{
		ArgumentNullException.ThrowIfNull(builder);
		tags ??= DefaultTags;
		return builder.Add(new HealthCheckRegistration(
			name,
			sp => ActivatorUtilities.CreateInstance<SerializationHealthCheck>(sp),
			failureStatus,
			tags));
	}

	/// <summary>Adds the streaming handler health check.</summary>
	/// <param name="builder">The health checks builder.</param>
	/// <param name="name">The health check name.</param>
	/// <param name="failureStatus">Optional failure status.</param>
	/// <param name="tags">Optional tags for filtering.</param>
	/// <param name="allowAssemblyScan">
	/// When <see langword="true"/>, and no registered streaming handler resolves, the check also scans
	/// every loaded assembly for handler implementations and reports them as present-but-unregistered.
	/// Off by default: a scan reports compiled types rather than registrations, so an opted-in check can
	/// describe a subsystem the deployment does not have, and under trimming can miss one it does.
	/// </param>
	/// <returns>The health checks builder for chaining.</returns>
	public static IHealthChecksBuilder AddStreamingHandlerHealthCheck(
		this IHealthChecksBuilder builder,
		string name = "streaming-handler",
		HealthStatus? failureStatus = null,
		IEnumerable<string>? tags = null,
		bool allowAssemblyScan = false)
	{
		ArgumentNullException.ThrowIfNull(builder);
		tags ??= DefaultTags;

		// Captured, not snapshotted: the factory runs at resolution time, so handlers registered after
		// this call are still part of the declared set.
		var services = builder.Services;

		return builder.Add(new HealthCheckRegistration(
			name,
			sp => new StreamingHandlerHealthCheck(sp, DeclaredStreamingHandlerServiceTypes(services), allowAssemblyScan),
			failureStatus,
			tags));
	}

	/// <summary>
	/// Collects the closed streaming-handler service types the consumer registered. This is the
	/// declared handler set: it names registrations, which is what the health check reports on.
	/// </summary>
	/// <param name="services">The service collection to read registrations from.</param>
	/// <returns>The distinct closed streaming-handler service types.</returns>
	private static IReadOnlyList<Type> DeclaredStreamingHandlerServiceTypes(IServiceCollection services)
	{
		List<Type> declared = [];

		foreach (var descriptor in services)
		{
			var serviceType = descriptor.ServiceType;
			if (serviceType.IsGenericType
				&& !serviceType.IsGenericTypeDefinition
				&& serviceType.GetGenericTypeDefinition() == typeof(IStreamingDocumentHandler<,>)
				&& !declared.Contains(serviceType))
			{
				declared.Add(serviceType);
			}
		}

		return declared;
	}

	/// <summary>Adds all Dispatch core health checks (serialization, pipeline integrity, streaming handler).</summary>
	/// <param name="builder">The health checks builder.</param>
	/// <param name="failureStatus">Optional failure status applied to every registered check.</param>
	/// <param name="tags">Optional tags for filtering, applied to every registered check.</param>
	/// <returns>The health checks builder for chaining.</returns>
	public static IHealthChecksBuilder AddDispatchCoreHealthChecks(
		this IHealthChecksBuilder builder,
		HealthStatus? failureStatus = null,
		IEnumerable<string>? tags = null)
	{
		ArgumentNullException.ThrowIfNull(builder);
		return builder
			.AddSerializationHealthCheck(failureStatus: failureStatus, tags: tags)
			.AddStreamingHandlerHealthCheck(failureStatus: failureStatus, tags: tags);
	}

	private static readonly string[] DefaultTags = ["excalibur", "dispatch"];
}
