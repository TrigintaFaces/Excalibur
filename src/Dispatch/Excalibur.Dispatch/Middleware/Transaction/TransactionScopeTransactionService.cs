// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Transactions;

namespace Excalibur.Dispatch.Middleware.Transaction;

/// <summary>
/// The default <see cref="ITransactionService"/>: each transaction is a
/// <see cref="TransactionScope"/> that flows across <see langword="await"/>.
/// </summary>
/// <remarks>
/// <para>
/// The scope makes its transaction ambient, so a connection the handler opens enlists in it without being
/// handed anything, provided its ADO.NET provider enlists in <c>System.Transactions</c>. Committing the
/// transaction completes and disposes the scope; rolling back disposes it without completing.
/// </para>
/// <para>
/// A dispatch made from inside a handler that is already in a transaction joins that transaction rather
/// than starting a second one, so a rollback anywhere rolls back all of it.
/// </para>
/// <para>
/// Whether a transaction is promoted to a distributed one is decided by the resource managers that enlist
/// in it, not here.
/// </para>
/// </remarks>
internal sealed class TransactionScopeTransactionService : ITransactionService
{
	/// <inheritdoc />
	/// <remarks>
	/// Deliberately not <see langword="async"/>. A scope makes its transaction ambient through the execution
	/// context, and a change made to the execution context inside an async method is undone when that method
	/// returns: the caller would receive a transaction that was ambient for nobody.
	/// </remarks>
	public Task<ITransaction> BeginTransactionAsync(TransactionConfiguration configuration, CancellationToken cancellationToken)
	{
		if (cancellationToken.IsCancellationRequested)
		{
			return Task.FromCanceled<ITransaction>(cancellationToken);
		}

		// The requested values are honoured as given. This previously took an object and fell back to
		// ReadCommitted whenever the cast missed, which silently discarded the level the host asked for.
		var options = new System.Transactions.TransactionOptions
		{
			IsolationLevel = configuration.IsolationLevel,
			Timeout = configuration.Timeout,
		};

		return Task.FromResult<ITransaction>(new ScopeTransaction(options, configuration.ScopeOption));
	}

	private sealed class ScopeTransaction : ITransaction
	{
		private readonly TransactionScope _scope;
		private volatile bool _disposed;

		public ScopeTransaction(System.Transactions.TransactionOptions options, TransactionScopeOption scopeOption)
		{
			_scope = new TransactionScope(scopeOption, options, TransactionScopeAsyncFlowOption.Enabled);

			// Suppress leaves NO ambient transaction, so Transaction.Current is null by design and there is
			// no local identifier to read. Reading it unconditionally is what made this path unreachable
			// before the scope option was honoured: the hardcoded Required could never produce a null.
			Id = System.Transactions.Transaction.Current?.TransactionInformation.LocalIdentifier
				?? $"suppressed:{Guid.NewGuid():N}";
		}

		/// <inheritdoc />
		public string Id { get; }

		/// <inheritdoc />
		/// <remarks>
		/// Disposing the completed scope is what commits, so it happens here: a commit that fails is reported
		/// by the commit, not by a later disposal.
		/// </remarks>
		public Task CommitAsync(CancellationToken cancellationToken)
		{
			if (!_disposed)
			{
				_scope.Complete();
				Dispose();
			}

			return Task.CompletedTask;
		}

		/// <inheritdoc />
		public Task RollbackAsync(CancellationToken cancellationToken)
		{
			Dispose();
			return Task.CompletedTask;
		}

		/// <inheritdoc />
		public void Dispose()
		{
			if (_disposed)
			{
				return;
			}

			_disposed = true;
			_scope.Dispose();
		}
	}
}
