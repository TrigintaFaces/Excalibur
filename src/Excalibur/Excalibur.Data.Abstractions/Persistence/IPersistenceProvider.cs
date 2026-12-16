// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Data.Persistence;

/// <summary>
/// Defines the contract for persistence providers that manage DataRequest execution and lifecycle.
/// Providers focus on connection management and infrastructure concerns rather than specific CRUD operations.
/// </summary>
/// <remarks>
/// <para>
/// This is the core interface with ≤5 members. Optional capabilities are accessed via
/// <see cref="GetService"/>:
/// </para>
/// <list type="bullet">
/// <item><description><see cref="IPersistenceProviderHealth"/> — health checks, metrics, pool stats</description></item>
/// <item><description><see cref="IPersistenceProviderTransaction"/> — ambient transaction scopes and transactional request execution</description></item>
/// <item><description><see cref="IPersistenceProviderConnection"/> — connection string and retry policy</description></item>
/// </list>
/// </remarks>
public interface IPersistenceProvider : IAsyncDisposable, IDisposable
{
	/// <summary>
	/// Gets the identity of this configured provider instance.
	/// </summary>
	/// <remarks>
	/// <para>
	/// This is the instance dimension, not the engine dimension. Two instances of the same engine
	/// configured separately report different names, which is what lets a consumer tell them apart in
	/// health output, logs and metrics. The engine an instance runs on is reported separately, under the
	/// <c>Provider</c> key of <see cref="IPersistenceProviderHealth.GetMetricsAsync"/>.
	/// </para>
	/// <para>
	/// The value is non-<see langword="null"/> and non-empty, is established at construction, and does
	/// not change for the lifetime of the instance — it is readable before <see cref="InitializeAsync"/>
	/// and after disposal. When no name is configured it falls back to a stable per-implementation
	/// default.
	/// </para>
	/// <para>
	/// Known gap: a provider instance shared across several configuration entries reports a single
	/// identity, because the shared instance is one object.
	/// </para>
	/// </remarks>
	/// <value>
	/// The identity of this configured provider instance.
	/// </value>
	string Name { get; }

	/// <summary>
	/// Gets the family of store this provider talks to, such as <c>"SQL"</c>, <c>"Document"</c> or
	/// <c>"KeyValue"</c>.
	/// </summary>
	/// <remarks>
	/// This is the family, not the engine and not the instance: several engines share a family, and it is
	/// what a consumer branches on when the shape of the store matters more than which product it is. It
	/// is a fixed literal, constant per implementation, and MUST NOT vary with configuration. For the
	/// engine, read the <c>Provider</c> key of
	/// <see cref="IPersistenceProviderHealth.GetMetricsAsync"/>; for the configured instance, read
	/// <see cref="Name"/>.
	/// </remarks>
	/// <value>
	/// The family of store this provider talks to.
	/// </value>
	string ProviderType { get; }

	/// <summary>
	/// Brings the provider's connection to its configured store up, and performs any one-time setup that
	/// store needs.
	/// </summary>
	/// <param name="cancellationToken"> The cancellation token. </param>
	/// <returns> A task representing the asynchronous operation. </returns>
	/// <remarks>
	/// Configuration is NOT a parameter here, and that is deliberate: it is a construction-time concern,
	/// as <see cref="Name"/> three members above already states — the value "is established at
	/// construction" and "is readable before <see cref="InitializeAsync"/>". Options reach a provider
	/// through its constructor, which is also the first-party shape:
	/// <c>IHostedService.StartAsync</c> takes a token and nothing else.
	/// <para>
	/// This method used to take an <c>IPersistenceOptions</c>, and removing it closed three defects
	/// rather than merely tidying a signature. Two implementations type-tested the argument and copied
	/// fields out of it with no else branch, so passing any other <c>IPersistenceOptions</c> — the base
	/// type this parameter was declared as — reconfigured nothing and returned normally, which is
	/// indistinguishable from success. Two others rejected <see langword="null"/> while nine accepted it,
	/// so the same call was valid against one provider and threw against another. And a consumer had no
	/// way to tell which, because the contract did not say.
	/// </para>
	/// </remarks>
	Task InitializeAsync(CancellationToken cancellationToken);

	/// <summary>
	/// Gets an implementation-specific service. Use to access optional capabilities
	/// such as <see cref="IPersistenceProviderHealth"/>, <see cref="IPersistenceProviderTransaction"/>,
	/// <see cref="IPersistenceProviderConnection"/>, or provider-specific features.
	/// </summary>
	/// <param name="serviceType">The type of the requested service.</param>
	/// <returns>The service instance, or <see langword="null"/> if not supported.</returns>
	/// <remarks>
	/// The default implementation answers for any capability this instance itself implements. Leaf
	/// providers need not override it. Decorators MUST override it to defer unknown capabilities to the
	/// provider they wrap; a decorator that does not forward silently disables the capability beneath it.
	/// </remarks>
	/// <exception cref="ArgumentNullException"> Thrown when <paramref name="serviceType"/> is null. </exception>
	object? GetService(Type serviceType)
	{
		ArgumentNullException.ThrowIfNull(serviceType);

		return serviceType.IsInstanceOfType(this) ? this : null;
	}
}
