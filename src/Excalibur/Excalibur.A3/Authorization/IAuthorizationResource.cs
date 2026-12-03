// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.A3.Authorization;

/// <summary>
/// Implemented by a message that names the resource its <see cref="RequirePermissionAttribute"/> permissions apply to.
/// </summary>
/// <remarks>
/// <para>
/// Every <see cref="RequirePermissionAttribute"/> on a message that implements this interface is checked against the
/// resource it returns, so a grant scoped to one resource does not authorize the same action on another. A message that
/// does not implement it is checked against the permission alone.
/// </para>
/// <para>
/// The authorization middleware reads the identifier through this interface rather than by property name, so the
/// check needs no reflection and keeps working when the application is trimmed or compiled ahead of time.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// [RequirePermission("orders.update")]
/// public sealed class UpdateOrderCommand : IDispatchAction, IAuthorizationResource
/// {
///     public Guid OrderId { get; init; }
///
///     string? IAuthorizationResource.ResourceId => OrderId.ToString();
/// }
/// </code>
/// </example>
public interface IAuthorizationResource
{
	/// <summary>
	/// Gets the identifier of the resource the message acts on.
	/// </summary>
	/// <value>The resource identifier, or <see langword="null"/> when the message acts on no single resource.</value>
	string? ResourceId { get; }
}
