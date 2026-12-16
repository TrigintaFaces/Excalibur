// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Domain.Model;

namespace Excalibur.EventSourcing.Decorators;

/// <summary>
/// Abstract base class for <see cref="ISnapshotStore"/> decorators.
/// All methods are virtual and forward to the inner store by default.
/// </summary>
/// <remarks>
/// <para>
/// Follows the <c>DelegatingHandler</c> / <c>DelegatingChatClient</c> pattern from Microsoft.
/// Subclasses override only the methods they need to intercept.
/// </para>
/// </remarks>
public abstract class DelegatingSnapshotStore : ISnapshotStore, Excalibur.Dispatch.IStoreDecorator
{
	/// <inheritdoc />
	object Excalibur.Dispatch.IStoreDecorator.InnerStore => Inner;

	/// <summary>
	/// Gets the inner snapshot store being decorated.
	/// </summary>
	protected ISnapshotStore Inner { get; }

	/// <summary>
	/// Initializes a new instance of the <see cref="DelegatingSnapshotStore"/> class.
	/// </summary>
	/// <param name="inner">The inner snapshot store to delegate to.</param>
	protected DelegatingSnapshotStore(ISnapshotStore inner)
	{
		Inner = inner ?? throw new ArgumentNullException(nameof(inner));
	}

	/// <summary>
	/// Resolves an optional capability, answering for this decorator when it provides one itself and
	/// otherwise for the store it wraps.
	/// </summary>
	/// <param name="serviceType">The capability interface to resolve.</param>
	/// <returns>The capability, or <see langword="null"/> when nothing in the chain provides it.</returns>
	/// <remarks>
	/// Without this, every capability of the wrapped store disappears behind the decorator: a decorator's
	/// interface list is fixed when it is compiled, while what the store beneath it provides is known only
	/// at run time. A subclass that provides a capability itself rather than forwarding it overrides this.
	/// </remarks>
	/// <exception cref="ArgumentNullException"><paramref name="serviceType"/> is <see langword="null"/>.</exception>
	public virtual object? GetService(Type serviceType)
	{
		ArgumentNullException.ThrowIfNull(serviceType);

		return serviceType.IsInstanceOfType(this) ? this : Inner.GetService(serviceType);
	}

	/// <inheritdoc />
	public virtual ValueTask<ISnapshot?> GetLatestSnapshotAsync(
		string aggregateId,
		string aggregateType,
		CancellationToken cancellationToken)
		=> Inner.GetLatestSnapshotAsync(aggregateId, aggregateType, cancellationToken);

	/// <inheritdoc />
	public virtual ValueTask SaveSnapshotAsync(
		ISnapshot snapshot,
		CancellationToken cancellationToken)
		=> Inner.SaveSnapshotAsync(snapshot, cancellationToken);

	/// <inheritdoc />
	public virtual ValueTask DeleteSnapshotsAsync(
		string aggregateId,
		string aggregateType,
		CancellationToken cancellationToken)
		=> Inner.DeleteSnapshotsAsync(aggregateId, aggregateType, cancellationToken);

	/// <inheritdoc />
	public virtual ValueTask DeleteSnapshotsOlderThanAsync(
		string aggregateId,
		string aggregateType,
		long olderThanVersion,
		CancellationToken cancellationToken)
		=> Inner.DeleteSnapshotsOlderThanAsync(aggregateId, aggregateType, olderThanVersion, cancellationToken);
}
