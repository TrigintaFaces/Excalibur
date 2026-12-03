// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Dispatch.Features;

/// <summary>
/// Records whether a dispatch was received from outside the process.
/// </summary>
/// <remarks>
/// <para>
/// The framework's receive paths set <see cref="MessageDirection.Inbound"/> when they build the context
/// for a received message. A consumer that receives messages through its own loop and dispatches them
/// sets it the same way, through
/// <see cref="MessageContextFeatureExtensions.SetMessageDirection(IMessageContext, MessageDirection)"/>.
/// </para>
/// <para>
/// It is a typed feature, never a header or an <see cref="IMessageContext.Items"/> entry, so nothing a
/// sender puts on the wire can set or clear it. Security middleware that must behave differently for a
/// received message, such as signature verification, reads it from here.
/// </para>
/// <para>
/// It is deliberately NOT propagated to child contexts: a message dispatched while handling a received
/// one originates in this process.
/// </para>
/// </remarks>
public interface IMessageDirectionFeature
{
	/// <summary>
	/// Gets or sets where the dispatch came from.
	/// </summary>
	/// <value>The direction; <see cref="MessageDirection.Unspecified"/> unless a receive path set it.</value>
	MessageDirection Direction { get; set; }
}
