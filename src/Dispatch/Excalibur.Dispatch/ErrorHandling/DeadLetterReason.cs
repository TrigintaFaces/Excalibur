// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


namespace Excalibur.Dispatch.ErrorHandling;

/// <summary>
/// Specifies the reason why a message was moved to the dead letter queue.
/// </summary>
public enum DeadLetterReason
{
	/// <summary>
	/// Message exceeded the maximum number of retry attempts.
	/// </summary>
	MaxRetriesExceeded = 0,

	/// <summary>
	/// Circuit breaker was open, preventing message delivery.
	/// </summary>
	CircuitBreakerOpen = 1,

	/// <summary>
	/// Message could not be deserialized.
	/// </summary>
	DeserializationFailed = 2,

	/// <summary>
	/// No handler was found for the message type.
	/// </summary>
	HandlerNotFound = 3,

	/// <summary>
	/// Message failed validation.
	/// </summary>
	ValidationFailed = 4,

	/// <summary>
	/// Message was manually rejected by a handler.
	/// </summary>
	ManualRejection = 5,

	/// <summary>
	/// Message expired before it could be processed. <b>NEVER PRODUCED TODAY</b> — no outbox or inbox path
	/// evaluates message expiry, so nothing assigns this reason and a consumer switching on it has an
	/// unreachable branch.
	/// </summary>
	/// <remarks>
	/// The member is retained rather than removed because it is the correct name for the outcome once
	/// expiry is evaluated, and removing a shipped enum member would break consumers who already switch
	/// exhaustively over this type for no behavioural gain. What was wrong was describing it as though it
	/// occurred.
	/// </remarks>
	MessageExpired = 6,

	/// <summary>
	/// Authorization failed for the message.
	/// </summary>
	AuthorizationFailed = 7,

	/// <summary>
	/// Unhandled exception occurred during processing.
	/// </summary>
	UnhandledException = 8,

	/// <summary>
	/// Message was poisoned (repeatedly causing failures).
	/// </summary>
	PoisonMessage = 9,

	/// <summary>
	/// Unknown or unspecified reason.
	/// </summary>
	Unknown = 99,
}
