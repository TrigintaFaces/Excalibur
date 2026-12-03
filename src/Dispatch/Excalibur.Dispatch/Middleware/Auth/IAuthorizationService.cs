// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Security.Claims;

namespace Excalibur.Dispatch.Middleware.Auth;

/// <summary>
/// Service interface for evaluating authorization policies.
/// </summary>
public interface IAuthorizationService
{
	/// <summary>
	/// Evaluates authorization policy for a message.
	/// </summary>
	/// <param name="message"> The message being authorized. </param>
	/// <param name="context"> The message context. </param>
	/// <param name="principal">
	/// The authenticated principal established by an authentication step. It is never built from message metadata,
	/// so its claims and roles are the only identity the implementation should authorize against.
	/// </param>
	/// <param name="cancellationToken"> Cancellation token. </param>
	/// <returns> Authorization result indicating success or failure. </returns>
	Task<AuthorizationResult> AuthorizeAsync(
		IDispatchMessage message,
		IMessageContext context,
		ClaimsPrincipal principal,
		CancellationToken cancellationToken);
}
