// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Dispatch.Messaging;

/// <summary>
/// What the ambient context holder publishes for a recycled context: it stands for one lifetime of the
/// instance and is revoked when the instance is reset, so a flow that captured it earlier reads no context
/// rather than whatever message the instance carries next.
/// </summary>
internal sealed class AmbientMessageContextSlot(IMessageContext context)
{
	private volatile IMessageContext? _context = context;

	/// <summary>Gets the context, or <see langword="null"/> once its lifetime has ended.</summary>
	public IMessageContext? Context => _context;

	/// <summary>Ends the lifetime this slot stands for.</summary>
	public void Revoke() => _context = null;
}
