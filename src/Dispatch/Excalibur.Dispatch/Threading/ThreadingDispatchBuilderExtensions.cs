// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0



using Excalibur.Dispatch.Configuration;

using Microsoft.Extensions.DependencyInjection;
using Excalibur.Dispatch.Threading;
using Excalibur.Dispatch;

namespace Microsoft.Extensions.DependencyInjection;
/// <summary>
/// Extension methods for configuring threading and concurrency features in the Dispatch message processing pipeline. Provides fluent API
/// for enabling parallel processing, thread pooling, keyed locking, and performance optimization.
/// </summary>
/// <remarks>
/// <para>
/// These extensions enable fine-grained control over message processing concurrency, allowing applications to optimize throughput, resource
/// utilization, and system responsiveness based on specific workload characteristics and infrastructure constraints.
/// </para>
/// <para>
/// Threading configuration should be coordinated with other system resources including:
/// - Database connection pooling limits
/// - External service rate limits and capacity
/// - Memory availability and garbage collection patterns
/// - CPU utilization and thermal constraints.
/// </para>
/// </remarks>
public static class ThreadingDispatchBuilderExtensions
{
	/// <summary>
	/// Adds essential threading services to the Dispatch message processing pipeline. Enables concurrent message processing, thread pool
	/// management, and synchronization primitives.
	/// </summary>
	/// <param name="builder"> The dispatch builder to configure with threading capabilities. </param>
	/// <returns> The dispatch builder for fluent configuration chaining. </returns>
	/// <exception cref="ArgumentNullException"> Thrown when <paramref name="builder" /> is null. </exception>
	/// <remarks>
	/// <para>
	/// This method registers core threading services including:
	/// - Parallel message processing coordinators
	/// - Thread-safe message queuing mechanisms
	/// - Synchronization primitives for resource coordination
	/// - Performance monitoring and metrics collection.
	/// </para>
	/// <para> Should be called early in the configuration pipeline before other features that depend on concurrent processing capabilities. </para>
	/// </remarks>
	public static IDispatchBuilder UseThreading(this IDispatchBuilder builder)
	{
		ArgumentNullException.ThrowIfNull(builder);

		_ = builder.Services.AddDispatchThreading();
		return builder;
	}

	/// <summary>
	/// Registers a custom keyed lock implementation for coordinating access to shared resources. Enables fine-grained synchronization based
	/// on message keys, entity IDs, or other business identifiers.
	/// </summary>
	/// <param name="builder"> The dispatch builder to configure with keyed locking. </param>
	/// <param name="keyedLock"> The keyed lock implementation to register as a singleton service. </param>
	/// <returns> The dispatch builder for fluent configuration chaining. </returns>
	/// <exception cref="ArgumentNullException"> Thrown when <paramref name="builder" /> or <paramref name="keyedLock" /> is null. </exception>
	/// <remarks>
	/// <para>
	/// Keyed locking enables sophisticated coordination patterns including:
	/// - Entity-level locking to prevent concurrent modification conflicts
	/// - Partition-based locking for scalable resource access control
	/// - Business rule enforcement through synchronized processing
	/// - Integration with external locking services (Redis, database locks, etc.)
	/// </para>
	/// <para>
	/// The provided implementation should be thread-safe and efficient, as it will be used concurrently across the entire message
	/// processing pipeline.
	/// </para>
	/// </remarks>
	public static IDispatchBuilder WithKeyedLock(this IDispatchBuilder builder, IKeyedLock keyedLock)
	{
		ArgumentNullException.ThrowIfNull(builder);
		ArgumentNullException.ThrowIfNull(keyedLock);

		_ = builder.Services.AddSingleton(keyedLock);
		return builder;
	}
}
