// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Features;

namespace Excalibur.Security;

/// <summary>
/// Answers, from what the pipeline recorded, whether a dispatch crosses the process boundary.
/// </summary>
internal static class MessageBoundary
{
	private const string LocalEndpoint = "local";

	/// <summary>
	/// Whether the dispatcher routed this dispatch to a transport endpoint, so the terminal step will hand it
	/// to a transport to send.
	/// </summary>
	public static bool LeavesTheProcess(IMessageContext context)
	{
		if (context.GetRoutingDecision() is not { Endpoints: { Count: > 0 } endpoints })
		{
			return false;
		}

		foreach (var endpoint in endpoints)
		{
			if (!string.Equals(endpoint, LocalEndpoint, StringComparison.OrdinalIgnoreCase))
			{
				return true;
			}
		}

		return false;
	}

	/// <summary>
	/// Whether a receive path recorded this dispatch as received from outside the process.
	/// </summary>
	public static bool IsInbound(IMessageContext context) =>
		context.GetMessageDirection() == MessageDirection.Inbound;
}
