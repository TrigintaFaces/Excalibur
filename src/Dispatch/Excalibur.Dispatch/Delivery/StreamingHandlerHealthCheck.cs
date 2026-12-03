// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;

using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Excalibur.Dispatch.Delivery;

/// <summary>
/// Health check for the streaming document handler subsystem.
/// </summary>
/// <remarks>
/// <para>
/// Verifies that at least one <see cref="IStreamingDocumentHandler{TDocument, TOutput}"/>
/// implementation is registered in DI and can be resolved. Reports:
/// </para>
/// <list type="bullet">
///   <item><b>Healthy:</b> At least one declared streaming handler resolved from the service provider</item>
///   <item><b>Degraded:</b> No streaming handler resolved (may be intentional in non-streaming deployments)</item>
///   <item><b>Unhealthy:</b> Handler resolution failed with an exception</item>
/// </list>
/// <para>
/// The handler set is <em>declared</em>: it is the closed <see cref="IStreamingDocumentHandler{TDocument, TOutput}"/>
/// service types the consumer registered, and each is resolved through the service provider before it
/// counts. A handler type that is merely compiled into a loaded assembly is not a registration and does
/// not make this check healthy. An assembly scan over the whole host remains available as an explicit
/// opt-in and is off by default: a scan reports types rather than registrations, so it can report a
/// healthy subsystem the deployment does not have -- and, under trimming, an absent one it does.
/// </para>
/// </remarks>
internal sealed class StreamingHandlerHealthCheck : IHealthCheck
{
	private readonly IServiceProvider? _services;
	private readonly IReadOnlyList<Type> _declaredHandlerServiceTypes;
	private readonly bool _allowAssemblyScan;
	private volatile IReadOnlyList<Type>? _scannedHandlerTypes;

	/// <summary>
	/// Initializes a new instance of the <see cref="StreamingHandlerHealthCheck"/> class with no
	/// declared handlers and the assembly scan off, so it reports Degraded rather than a status it
	/// cannot substantiate.
	/// </summary>
	public StreamingHandlerHealthCheck()
		: this(services: null, declaredHandlerServiceTypes: [], allowAssemblyScan: false)
	{
	}

	/// <summary>
	/// Initializes a new instance of the <see cref="StreamingHandlerHealthCheck"/> class.
	/// </summary>
	/// <param name="services">
	/// The service provider the declared handlers are resolved through, or <see langword="null"/> to
	/// skip resolution.
	/// </param>
	/// <param name="declaredHandlerServiceTypes">
	/// The closed streaming-handler service types the consumer registered. This is the declared source
	/// and the default.
	/// </param>
	/// <param name="allowAssemblyScan">
	/// When <see langword="true"/>, and no declared handler resolves, falls back to scanning every
	/// loaded assembly for implementations. Off by default.
	/// </param>
	public StreamingHandlerHealthCheck(
		IServiceProvider? services,
		IReadOnlyList<Type> declaredHandlerServiceTypes,
		bool allowAssemblyScan = false)
	{
		ArgumentNullException.ThrowIfNull(declaredHandlerServiceTypes);

		_services = services;
		_declaredHandlerServiceTypes = declaredHandlerServiceTypes;
		_allowAssemblyScan = allowAssemblyScan;
	}

	/// <inheritdoc />
	[UnconditionalSuppressMessage("Trimming", "IL2026:RequiresUnreferencedCode",
		Justification = "The assembly scan is reached only when the consumer opted into it; the default path resolves declared registrations.")]
	public Task<HealthCheckResult> CheckHealthAsync(
		HealthCheckContext context,
		CancellationToken cancellationToken)
	{
		var data = new Dictionary<string, object>(StringComparer.Ordinal);

		try
		{
			var resolved = ResolveDeclaredHandlers();

			data["registered_handler_count"] = resolved.Count;

			if (resolved.Count > 0)
			{
				data["handler_types"] = string.Join(", ", resolved.Select(static t => t.Name));

				return Task.FromResult(HealthCheckResult.Healthy(
					$"Streaming handler subsystem is healthy. {resolved.Count} handler(s) registered and resolvable.",
					data: data));
			}

			if (_allowAssemblyScan)
			{
				var scanned = _scannedHandlerTypes ??= DiscoverHandlerTypes();

				data["discovered_handler_count"] = scanned.Count;

				if (scanned.Count > 0)
				{
					data["handler_types"] = string.Join(", ", scanned.Select(static t => t.Name));

					return Task.FromResult(HealthCheckResult.Degraded(
						$"{scanned.Count} streaming handler type(s) are present in loaded assemblies but none is "
						+ "registered, so none can be resolved. Register the handlers to make the subsystem healthy.",
						data: data));
				}
			}

			return Task.FromResult(HealthCheckResult.Degraded(
				"No streaming document handler is registered. This is expected if streaming is not used.",
				data: data));
		}
		catch (Exception ex)
		{
			data["error"] = ex.Message;

			return Task.FromResult(HealthCheckResult.Unhealthy(
				$"Streaming handler health check failed: {ex.Message}",
				exception: ex,
				data: data));
		}
	}

	/// <summary>
	/// Resolves each declared handler service type through the service provider. A declared type that
	/// does not resolve is not counted, so the reported count is registrations that can actually be served.
	/// </summary>
	/// <returns> The declared service types that resolved. </returns>
	private List<Type> ResolveDeclaredHandlers()
	{
		List<Type> resolved = [];

		if (_services is null)
		{
			return resolved;
		}

		foreach (var serviceType in _declaredHandlerServiceTypes)
		{
			if (_services.GetService(serviceType) is not null)
			{
				resolved.Add(serviceType);
			}
		}

		return resolved;
	}

	/// <summary>
	/// Discovers streaming handler types via assembly scanning. Reached only when the consumer opted
	/// in; the result is cached to avoid repeated reflection on every health check invocation.
	/// </summary>
	/// <returns> The discovered handler implementation types. </returns>
	[RequiresUnreferencedCode("Uses AppDomain.GetAssemblies() and Type.GetInterfaces() to discover IStreamingDocumentHandler implementations at runtime.")]
	private static List<Type> DiscoverHandlerTypes() =>
		[.. AppDomain.CurrentDomain.GetAssemblies()
			.SelectMany(static a =>
			{
				try
				{
					return a.GetTypes();
				}
				catch
				{
					return [];
				}
			})
			.Where(static t => !t.IsAbstract && !t.IsInterface)
			.Where(static t => t.GetInterfaces().Any(static i =>
				i.IsGenericType &&
				i.GetGenericTypeDefinition() == typeof(IStreamingDocumentHandler<,>)))];
}
