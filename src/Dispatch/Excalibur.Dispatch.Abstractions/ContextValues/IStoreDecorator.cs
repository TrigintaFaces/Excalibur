// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Dispatch;

/// <summary>
/// Implemented by a persistence-store decorator to expose the store it wraps.
/// </summary>
/// <remarks>
/// <para>
/// A multi-tenant host refuses to start unless every registered tenant-owned store was attested by a
/// tenant-aware registration. It checks the store a contract actually resolves to, looking through each
/// decorator that implements this interface to the store underneath. A decorator that does not implement it
/// is judged as the store itself, and it is refused unless its own type was registered through a
/// tenant-aware registration.
/// </para>
/// <para>
/// The framework's store decorators and delegating base classes implement it. Implement it on a decorator of
/// your own when the decorator forwards every operation to <see cref="InnerStore"/> and adds no read or write
/// that bypasses it.
/// </para>
/// </remarks>
public interface IStoreDecorator
{
	/// <summary>
	/// Gets the store this decorator forwards to.
	/// </summary>
	/// <value>The wrapped store; never <see langword="null"/>.</value>
	object InnerStore { get; }
}
