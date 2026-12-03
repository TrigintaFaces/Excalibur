// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Dispatch.Outbox;

/// <summary>
/// Defines the infrastructure prerequisites checked by outbox staging configuration.
/// </summary>
public enum OutboxConsistencyMode
{
	/// <summary>
	/// Messages are buffered and staged after the handler completes.
	/// If the process crashes between handler completion and outbox staging,
	/// messages may be lost.
	/// </summary>
	EventuallyConsistent = 0,

	/// <summary>
	/// Requires a registered <see cref="IOutboxStore"/> and <c>TransactionMiddleware</c>
	/// during startup validation. This value does not select a transactional writer or guarantee
	/// atomicity. Atomic staging requires explicit provider transaction participation or the
	/// event-sourced repository's transactional staging strategy.
	/// </summary>
	Transactional = 1,
}
