// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Runtime.CompilerServices;

namespace Excalibur.Dispatch.Messaging;

/// <summary>
/// Provides flow-local storage for the current message context.
/// </summary>
/// <remarks>
/// Internal by design. Consumer code reaches the current context by DECLARING that it wants one --
/// a handler exposes a settable <see cref="IMessageContext"/> property or takes
/// <see cref="IMessageContextAccessor"/>, and a service that cannot take a dispatch-time parameter
/// injects <see cref="IMessageContextAccessor"/>. Both declarations are visible to the dispatcher,
/// which is what lets it skip publishing an ambient context on the ultra-local fast path (an
/// ExecutionContext copy-on-write, measured at 44% of the standard dispatch path and all of its
/// allocation) for handlers that declared they do not read one.
/// <para>
/// A public static read was the one declaration the dispatcher could NOT see, so it forced the cost
/// to be paid on every dispatch in case somebody was reading. Making this internal is what turns
/// "we cannot know" into "there is nothing to know".
/// </para>
/// </remarks>
internal static class MessageContextHolder
{
	// Holds the context itself, or, for a context that is recycled, the slot standing for its current lifetime.
	private static readonly AsyncLocal<object?> _current = new();

	/// <summary>
	/// Gets or sets the current message context.
	/// </summary>
	/// <value>
	/// The current message context, or <see langword="null"/> when none is set or the context set here has since
	/// been reset for reuse.
	/// </value>
	/// <remarks>
	/// A flow captures this value when it starts work it does not await. A pooled context is reset and handed
	/// to the next message when its dispatch returns, so reading the instance itself from such a flow would
	/// hand it the next message's tenant and identity. What is stored for a recycled context is a slot its next
	/// reset revokes, so such a flow reads no context and a dispatch from it starts a new root.
	/// </remarks>
	public static IMessageContext? Current
	{
		get
		{
			var value = _current.Value;
			return value is AmbientMessageContextSlot slot ? slot.Context : Unsafe.As<IMessageContext?>(value);
		}

		set => _current.Value = value is MessageContext context ? context.AmbientValue : value;
	}

	/// <summary>
	/// Publishes <paramref name="context"/> for the duration of a dispatch and returns what the flow held before,
	/// to be handed back to <see cref="Restore"/>.
	/// </summary>
	/// <remarks>
	/// What is returned is the stored value itself, not the context it stands for. A dispatch can outlive the
	/// message whose context the flow held (work a handler started and did not await), and by the time it
	/// restores, that pooled instance may carry another message. Putting the instance back through
	/// <see cref="Current"/> would publish its present lifetime; putting the stored value back publishes the
	/// one the flow actually held, which is revoked if that message has finished.
	/// </remarks>
	internal static object? Publish(IMessageContext context)
	{
		var previous = _current.Value;
		Current = context;
		return previous;
	}

	/// <summary>
	/// Puts back exactly the value <see cref="Publish"/> returned.
	/// </summary>
	internal static void Restore(object? previous) => _current.Value = previous;

	/// <summary>
	/// Clears the current message context.
	/// </summary>
	public static void Clear() => _current.Value = null;
}
