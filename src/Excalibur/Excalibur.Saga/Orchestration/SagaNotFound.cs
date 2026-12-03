// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Saga.Handlers;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Saga.Orchestration;

/// <summary>
/// The outcome of a continuation event that found no saga instance.
/// </summary>
internal static class SagaNotFound
{
	// Left on the message context so the saga middleware reports the dispatch as unsuccessful.
	internal const string ItemKey = "excalibur.saga.event.not-found";

	/// <summary>
	/// Invokes the registered not-found handler, then records on the context that nothing processed the event.
	/// </summary>
	/// <returns><see langword="false"/> when no handler is registered, so the caller logs instead.</returns>
	internal static async Task<bool> HandleAsync<TSaga>(
		IServiceProvider services, IMessageContext context, ISagaEvent evt, CancellationToken cancellationToken)
		where TSaga : class
	{
		var handler = services.GetService<ISagaNotFoundHandler<TSaga>>();
		if (handler is not null)
		{
			await handler.HandleAsync(evt, evt.SagaId, cancellationToken).ConfigureAwait(false);
		}

		// Set after the handler, so a handler that throws leaves no stale marker for a retried attempt.
		context.Items[ItemKey] = true;
		return handler is not null;
	}
}
