// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Configuration;
using Excalibur.Dispatch.Middleware.Transaction;
using Excalibur.Dispatch;

using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Microsoft.Extensions.DependencyInjection;
/// <summary>
/// Extension methods for adding transaction middleware to the dispatch pipeline.
/// </summary>
public static class TransactionPipelineExtensions
{
	/// <summary>
	/// Adds transaction middleware to the dispatch pipeline.
	/// </summary>
	/// <param name="builder"> The dispatch builder. </param>
	/// <returns> The builder for fluent configuration. </returns>
	/// <remarks>
	/// <para>
	/// The transaction middleware wraps downstream handlers in a transaction scope,
	/// ensuring that all operations within a single dispatch are committed or rolled
	/// back atomically.
	/// </para>
	/// <para>
	/// Transactions are <see cref="System.Transactions.TransactionScope"/>s that flow across
	/// <see langword="await"/>, unless the application registers its own
	/// <see cref="ITransactionService"/>, before or after this call, which then takes its place. A connection
	/// opened by the handler takes part when its ADO.NET provider enlists in an ambient
	/// <c>System.Transactions</c> transaction.
	/// </para>
	/// <para>
	/// Recommended pipeline order:
	/// <code>
	/// builder.UseAuthentication()
	///        .UseAuthorization()
	///        .UseValidation()
	///        .UseTransaction()         // Wrap handler execution in a transaction
	///        .UseOutbox();
	/// </code>
	/// </para>
	/// </remarks>
	public static IDispatchBuilder UseTransaction(this IDispatchBuilder builder)
	{
		ArgumentNullException.ThrowIfNull(builder);

		builder.Services.TryAddSingleton<ITransactionService, TransactionScopeTransactionService>();

		return builder.UseMiddleware<TransactionMiddleware>();
	}
}
