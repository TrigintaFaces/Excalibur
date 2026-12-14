// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Transactions;

namespace Excalibur.Dispatch.Middleware.Transaction;

/// <summary>
/// What the pipeline asks an <see cref="ITransactionService"/> for when it begins a transaction.
/// </summary>
/// <remarks>
/// <para>
/// The values are resolved per message: a <see cref="TransactionAttribute"/> on the message type wins,
/// and the host-wide options supply the rest. An implementation is expected to honour them, and to say so
/// by failing rather than quietly substituting its own — the isolation level in particular is a
/// correctness property of the handler that runs inside the transaction, not a hint.
/// </para>
/// <para>
/// This carries one value <see cref="System.Transactions.TransactionOptions"/> cannot, which is why the
/// pipeline does not pass that type instead: whether the host permits the transaction to be promoted to a
/// distributed one.
/// </para>
/// </remarks>
/// <param name="IsolationLevel">The isolation level the handler must run under.</param>
/// <param name="Timeout">How long the transaction may remain open before it is abandoned.</param>
/// <param name="EnableDistributedTransactions">
/// <see langword="true"/> if the host permits promotion to a distributed transaction. Promotion is decided
/// by the resource managers that enlist, so an implementation that cannot prevent it may ignore this;
/// one that can should refuse to promote when it is <see langword="false"/>.
/// </param>
/// <param name="ScopeOption">
/// How this message's transaction relates to one that is already in progress.
/// <list type="bullet">
/// <item>
/// <description>
/// <see cref="TransactionScopeOption.Required"/>, the default, ENLISTS in an ambient transaction when one
/// exists and starts one otherwise. This is what makes a consumer-owned scope around several dispatches
/// commit or roll back as a single unit, and it is why that is the default.
/// </description>
/// </item>
/// <item>
/// <description>
/// <see cref="TransactionScopeOption.RequiresNew"/> always starts an INDEPENDENT transaction, which
/// commits or rolls back without regard to the surrounding one. Use it for work that must survive the
/// caller's rollback, such as recording an attempt.
/// </description>
/// </item>
/// <item>
/// <description>
/// <see cref="TransactionScopeOption.Suppress"/> runs with NO ambient transaction, so nothing the handler
/// opens enlists. Use it for work that must not hold locks taken by the surrounding unit.
/// </description>
/// </item>
/// </list>
/// </param>
[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Auto)]
public readonly record struct TransactionConfiguration(
	IsolationLevel IsolationLevel,
	TimeSpan Timeout,
	bool EnableDistributedTransactions,
	TransactionScopeOption ScopeOption = TransactionScopeOption.Required);
