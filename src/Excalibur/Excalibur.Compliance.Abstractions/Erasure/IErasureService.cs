// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


namespace Excalibur.Compliance;

/// <summary>
/// Service for processing GDPR Article 17 erasure requests (Right to be Forgotten).
/// </summary>
/// <remarks>
/// <para>
/// This service implements cryptographic erasure by deleting encryption keys,
/// rendering all data encrypted with those keys irrecoverable. This approach provides:
/// - Mathematically provable data destruction
/// - Verifiable compliance evidence
/// - Integration with existing key hierarchy
/// </para>
/// <para>
/// The service supports a configurable grace period (default 72 hours) before key deletion
/// to allow for cancellation of mistaken requests and legal hold integration.
/// </para>
/// </remarks>
public interface IErasureService
{
	/// <summary>
	/// Submits an erasure request for a data subject.
	/// </summary>
	/// <param name="request">The erasure request details.</param>
	/// <param name="cancellationToken">Cancellation token.</param>
	/// <returns>Erasure request result with tracking ID and status.</returns>
	/// <exception cref="ArgumentNullException">Thrown when <paramref name="request"/> is null.</exception>
	/// <exception cref="ErasureException">Thrown when the request cannot be processed.</exception>
	Task<ErasureResult> RequestErasureAsync(
		ErasureRequest request,
		CancellationToken cancellationToken);

	/// <summary>
	/// Gets the current status of an erasure request.
	/// </summary>
	/// <param name="requestId">The erasure request tracking ID.</param>
	/// <param name="cancellationToken">Cancellation token.</param>
	/// <returns>Current status of the erasure request, or null if not found.</returns>
	Task<ErasureStatus?> GetStatusAsync(
		Guid requestId,
		CancellationToken cancellationToken);

	/// <summary>
	/// Cancels a pending erasure request (only during grace period).
	/// </summary>
	/// <param name="requestId">The erasure request tracking ID.</param>
	/// <param name="reason">Cancellation reason for audit trail.</param>
	/// <param name="cancelledBy">Identity of the person/system cancelling the request.</param>
	/// <param name="cancellationToken">Cancellation token.</param>
	/// <returns>True if cancelled successfully, false if request not found or already executed.</returns>
	/// <exception cref="InvalidOperationException">Thrown when request has already been executed.</exception>
	Task<bool> CancelErasureAsync(
		Guid requestId,
		string reason,
		string cancelledBy,
		CancellationToken cancellationToken);

	/// <summary>
	/// Generates a compliance certificate for a completed erasure request.
	/// </summary>
	/// <param name="requestId">The erasure request tracking ID.</param>
	/// <param name="cancellationToken">Cancellation token.</param>
	/// <returns>
	/// The signed certificate recording the request. It is a record of the request, not proof that the
	/// data was disposed of: the evidence of disposal is the key-management service's record of each key
	/// deletion.
	/// </returns>
	/// <exception cref="InvalidOperationException">Thrown when request is not completed.</exception>
	/// <exception cref="KeyNotFoundException">Thrown when request is not found.</exception>
	Task<ErasureCertificate> GenerateCertificateAsync(
		Guid requestId,
		CancellationToken cancellationToken);
}

/// <summary>
/// Result of an erasure execution operation.
/// </summary>
public sealed record ErasureExecutionResult
{
	/// <summary>
	/// Gets whether the erasure executed successfully.
	/// </summary>
	public required ErasureExecutionOutcome Outcome { get; init; }

	/// <summary>
	/// Gets a value indicating whether the erasure ran and covered everything it was asked to cover.
	/// </summary>
	/// <value>
	/// <see langword="true"/> only when <see cref="Outcome"/> is
	/// <see cref="ErasureExecutionOutcome.Succeeded"/>; otherwise <see langword="false"/>.
	/// </value>
	/// <remarks>
	/// <b>DERIVED, and no longer settable, because it cannot express what callers need to know.</b> It
	/// reads exactly as it always did — true for a full success and false for everything else — so no
	/// existing caller's behaviour changes. What it could never say is WHY it is false, and the
	/// difference between "attempted and failed" and "declined, nothing destroyed" decides whether
	/// retrying is correct. Read <see cref="Outcome"/> for that; this remains for the common case of
	/// asking only whether the erasure is done.
	/// </remarks>
	public bool Success => Outcome == ErasureExecutionOutcome.Succeeded;

	/// <summary>
	/// Gets the error message if execution failed.
	/// </summary>
	public string? ErrorMessage { get; init; }

	/// <summary>
	/// Gets the number of encryption keys deleted.
	/// </summary>
	public int KeysDeleted { get; init; }

	/// <summary>
	/// Gets the number of data records affected.
	/// </summary>
	public int RecordsAffected { get; init; }

	/// <summary>
	/// Creates a successful execution result.
	/// </summary>
	public static ErasureExecutionResult Succeeded(int keysDeleted, int recordsAffected) => new()
	{
		Outcome = ErasureExecutionOutcome.Succeeded,
		KeysDeleted = keysDeleted,
		RecordsAffected = recordsAffected
	};

	/// <summary>
	/// Creates a partially succeeded execution result where some contributors or key deletions failed.
	/// </summary>
	public static ErasureExecutionResult PartiallySucceeded(int keysDeleted, int recordsAffected, string errorMessage) => new()
	{
		Outcome = ErasureExecutionOutcome.PartiallyCompleted,
		KeysDeleted = keysDeleted,
		RecordsAffected = recordsAffected,
		ErrorMessage = errorMessage,
	};

	/// <summary>
	/// Creates a result for an erasure that did everything it was asked to do, and for which personal data of
	/// the same data subject was written while it was running.
	/// </summary>
	/// <param name="keysDeleted">The number of keys destroyed.</param>
	/// <param name="recordsAffected">The number of records the contributors reported acting on.</param>
	/// <param name="errorMessage">What was found, naming the handles that were live again when the erasure finished.</param>
	/// <returns>A result whose <see cref="Success"/> is <see langword="false"/>.</returns>
	/// <remarks>
	/// <see cref="Success"/> is <see langword="false"/> because the erasure did not cover everything it
	/// reported on, and a caller that only asks "did it work" must not read this as a completed erasure. It is
	/// nonetheless distinct from <see cref="PartiallySucceeded"/>: nothing the erasure attempted failed. See
	/// <see cref="ErasureRequestStatus.CompletedExceptConcurrentWrites"/> for why the distinction is the fix
	/// rather than a nicety.
	/// </remarks>
	public static ErasureExecutionResult CompletedExceptConcurrentWrites(
		int keysDeleted,
		int recordsAffected,
		string errorMessage) => new()
		{
			Outcome = ErasureExecutionOutcome.CompletedExceptConcurrentWrites,
			KeysDeleted = keysDeleted,
			RecordsAffected = recordsAffected,
			ErrorMessage = errorMessage,
		};

	/// <summary>
	/// Creates a result for an erasure this executor DECLINED to perform, with nothing destroyed.
	/// </summary>
	/// <param name="reason">Why it was declined, recorded verbatim for the caller and the operator.</param>
	/// <returns>A result whose outcome is <see cref="ErasureExecutionOutcome.Refused"/>.</returns>
	/// <remarks>
	/// <b>Use this wherever the erasure was never attempted</b> — a legal hold deferring it, a request
	/// another executor already owns, a status that makes it ineligible, a request that does not exist.
	/// Reporting those as failures is what made a lawful Article 17(3) deferral read to a consumer as a
	/// failed erasure, and what let a correct withholding consume a retry budget until it became a
	/// terminal non-erasure.
	/// </remarks>
	public static ErasureExecutionResult Refused(string reason) => new()
	{
		Outcome = ErasureExecutionOutcome.Refused,
		ErrorMessage = reason,
	};

	/// <summary>
	/// Creates a result for an execution that lost custody of the request to another instance while it ran.
	/// </summary>
	/// <param name="keysDeleted">The keys this execution destroyed and recorded before it lost the request.</param>
	/// <param name="reason">What was lost and what this execution had already done, for the caller and the operator.</param>
	/// <returns>A result whose outcome is <see cref="ErasureExecutionOutcome.Superseded"/>.</returns>
	public static ErasureExecutionResult Superseded(int keysDeleted, string reason) => new()
	{
		Outcome = ErasureExecutionOutcome.Superseded,
		KeysDeleted = keysDeleted,
		ErrorMessage = reason,
	};

	/// <summary>
	/// Creates a result for an erasure that was ATTEMPTED and failed.
	/// </summary>
	/// <param name="errorMessage">What went wrong.</param>
	/// <returns>A result whose outcome is <see cref="ErasureExecutionOutcome.Failed"/>.</returns>
	/// <remarks>
	/// Reserved for a genuine fault. If the erasure was never attempted, use <see cref="Refused"/>: a
	/// refusal reported as a failure is retried, and retried to exhaustion becomes terminal.
	/// </remarks>
	public static ErasureExecutionResult Failed(string errorMessage) => new()
	{
		Outcome = ErasureExecutionOutcome.Failed,
		ErrorMessage = errorMessage
	};
}
