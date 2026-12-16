// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


namespace Excalibur.Dispatch.Middleware.Transaction;

/// <summary>
/// Service interface for managing transaction lifecycle.
/// </summary>
public interface ITransactionService
{
	/// <summary>
	/// Begins a new transaction with the specified configuration.
	/// </summary>
	/// <param name="configuration">
	/// The isolation level, timeout and distributed-promotion decision the pipeline resolved for this
	/// message. Honour these values; an implementation that cannot should throw rather than substitute its
	/// own, because the isolation level is a correctness property of the handler that runs inside the
	/// transaction.
	/// </param>
	/// <param name="cancellationToken"> Cancellation token. </param>
	/// <returns> A transaction instance. </returns>
	Task<ITransaction> BeginTransactionAsync(
		TransactionConfiguration configuration,
		CancellationToken cancellationToken);
}
