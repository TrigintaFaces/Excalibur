// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using System.Transactions;

namespace Excalibur.Dispatch.Middleware.Transaction;

/// <summary>
/// Attribute to configure transaction behavior for a message type.
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class TransactionAttribute : Attribute
{
	/// <summary>
	/// Gets or sets the transaction isolation level.
	/// </summary>
	/// <value>The current <see cref="IsolationLevel"/> value.</value>
	public IsolationLevel IsolationLevel { get; set; } = IsolationLevel.ReadCommitted;

	/// <summary>
	/// Gets or sets the transaction timeout in seconds.
	/// </summary>
	/// <value>The current <see cref="TimeoutSeconds"/> value.</value>
	public int TimeoutSeconds { get; set; } = 30;

	/// <summary>
	/// Gets or sets how this message's transaction relates to one already in progress.
	/// </summary>
	/// <value>
	/// Defaults to <see cref="TransactionScopeOption.Required"/>, which ENLISTS in an ambient transaction
	/// when one exists — so a consumer-owned scope around several dispatches commits as a single unit.
	/// <see cref="TransactionScopeOption.RequiresNew"/> starts an independent transaction;
	/// <see cref="TransactionScopeOption.Suppress"/> runs with no ambient transaction at all.
	/// </value>
	public TransactionScopeOption ScopeOption { get; set; } = TransactionScopeOption.Required;
}
