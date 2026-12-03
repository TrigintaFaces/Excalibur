// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using System.ComponentModel.DataAnnotations;

namespace Excalibur.Dispatch.Options.Configuration;

/// <summary>
/// Configuration options for performance optimizations.
/// </summary>
public sealed class PerformanceOptions
{
	/// <summary>
	/// Gets or sets a value indicating whether to enable type metadata caching.
	/// </summary>
	/// <value>The current <see cref="EnableTypeMetadataCaching"/> value.</value>
	public bool EnableTypeMetadataCaching { get; set; } = true;

	/// <summary>
	/// Gets or sets the size of the message pool for object reuse.
	/// </summary>
	/// <value>The current <see cref="MessagePoolSize"/> value.</value>
	[Range(1, int.MaxValue)]
	public int MessagePoolSize { get; set; } = 1000;

	/// <summary>
	/// Gets or sets a value indicating whether to use allocation-free middleware execution.
	/// </summary>
	/// <value>The current <see cref="UseAllocationFreeExecution"/> value.</value>
	public bool UseAllocationFreeExecution { get; set; } = true;

	/// <summary>
	/// Gets or sets a value indicating whether to automatically freeze caches when the application starts.
	/// </summary>
	/// <remarks>
	/// <para>
	/// PERF-22: When enabled (default), Dispatch will automatically freeze all internal caches
	/// when <see cref="Microsoft.Extensions.Hosting.IHostApplicationLifetime.ApplicationStarted"/> fires.
	/// This provides optimal production performance with zero configuration.
	/// </para>
	/// <para>
	/// Auto-freeze is automatically disabled when hot reload is detected via the
	/// <c>DOTNET_WATCH</c> or <c>DOTNET_MODIFIABLE_ASSEMBLIES</c> environment variables.
	/// This ensures handler discovery works correctly during development.
	/// </para>
	/// </remarks>
	/// <value>
	/// <see langword="true"/> to automatically freeze caches on startup; otherwise, <see langword="false"/>.
	/// Defaults to <see langword="true"/>.
	/// </value>
	public bool AutoFreezeOnStart { get; set; } = true;

	/// <summary>
	/// Gets or sets a value indicating whether direct-local success results should include full metadata.
	/// </summary>
	/// <remarks>
	/// When <see langword="false"/> (default), direct-local success uses minimal result objects for hot-path performance.
	/// </remarks>
	public bool EmitDirectLocalResultMetadata { get; set; }

	/// <summary>
	/// Gets or sets a value indicating whether to automatically promote stateless handlers to singleton lifetime.
	/// </summary>
	/// <remarks>
	/// <para>
	/// When enabled, a handler registered <c>Transient</c> is shared as one instance when Dispatch can prove it
	/// holds no per-message state: it does not receive the message context per dispatch, every constructor
	/// dependency is registered <c>Singleton</c>, and every instance field in its class hierarchy, base classes
	/// included, is <c>readonly</c> and holds an immutable scalar, a <see cref="string"/>, or a service registered
	/// <c>Singleton</c>. Anything else keeps the lifetime it was registered with. <c>Scoped</c> and
	/// <c>Singleton</c> registrations are never changed.
	/// </para>
	/// <para>
	/// Under Native AOT nothing is promoted, because the field metadata the proof reads can be incomplete there.
	/// In an application published trimmed but not ahead-of-time compiled the proof runs and is sound: the
	/// trimmer removes only fields that no code reads or writes, and such a field cannot hold state.
	/// </para>
	/// </remarks>
	/// <value>
	/// <see langword="false"/> by default: a handler gets the lifetime it was registered with. Set to
	/// <see langword="true"/> to opt in.
	/// </value>
	public bool AutoPromoteStatelessHandlersToSingleton { get; set; }
}
