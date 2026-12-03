// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Dispatch.Messaging;

/// <summary>
/// Provides access to the current message context during message processing operations.
/// </summary>
/// <remarks>
/// The accessor is opt-in: register it with <c>services.AddMessageContextAccessor()</c>. A handler does not
/// need it, because it is handed its context as a parameter of <c>HandleAsync</c>. A host that has not
/// registered the accessor publishes no ambient context, and resolving this interface there fails.
/// </remarks>
public interface IMessageContextAccessor
{
	/// <summary>
	/// Gets or sets the current message context. Can be null when no message is being processed.
	/// </summary>
	/// <value>
	/// The current message context. Can be null when no message is being processed.
	/// </value>
	IMessageContext? MessageContext { get; set; }
}
