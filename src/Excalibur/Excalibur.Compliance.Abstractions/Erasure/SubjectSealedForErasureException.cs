// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Compliance;

/// <summary>
/// Thrown when a key cannot be provisioned for a data subject because an erasure of that subject is in a
/// sealed phase, or was while the key was being provisioned. Nothing was created; the caller may retry.
/// </summary>
/// <remarks>
/// <para>
/// <b>Retryable, and the retry is the whole remedy.</b> An erasure seals its data subject only while it
/// enumerates that subject's keys, destroys them and records the outcome. It does not hold the seal while
/// it erases records from stores. A caller that catches this waits briefly and writes again.
/// </para>
/// <para>
/// <b>No key is returned and no value was encrypted.</b> The refusal happens before the encryption, so there
/// is nothing to undo. A key that the key store created during the refused attempt holds no data.
/// </para>
/// <para>
/// <b>A retry that succeeds writes NEW personal data for an erased subject.</b> The erasure covered what
/// existed when it completed; a write made afterwards is live data under a live key and is not erased until
/// the subject is erased again. Whether to make that write is the caller's decision.
/// </para>
/// <para>
/// <b>If the seal never clears,</b> the erasure holding it stopped before it finished. It clears when that
/// erasure request is executed again and completes, which a running erasure scheduler does on its own once
/// the request's claim has lapsed. <see cref="ErasureRequestId"/> names the request to execute.
/// </para>
/// </remarks>
public sealed class SubjectSealedForErasureException : InvalidOperationException
{
	/// <summary>Initializes a new instance of the <see cref="SubjectSealedForErasureException"/> class.</summary>
	public SubjectSealedForErasureException()
		: base("A key cannot be provisioned for this data subject while an erasure of the subject is sealed. Retry.")
	{
	}

	/// <summary>Initializes a new instance of the <see cref="SubjectSealedForErasureException"/> class.</summary>
	/// <param name="message">The message describing the refusal.</param>
	public SubjectSealedForErasureException(string message)
		: base(message)
	{
	}

	/// <summary>Initializes a new instance of the <see cref="SubjectSealedForErasureException"/> class.</summary>
	/// <param name="message">The message describing the refusal.</param>
	/// <param name="innerException">The exception that caused this one.</param>
	public SubjectSealedForErasureException(string message, Exception? innerException)
		: base(message, innerException)
	{
	}

	/// <summary>
	/// Gets the erasure request holding the seal, when the store could name it.
	/// </summary>
	/// <value>
	/// The request whose execution clears the seal, or <see langword="null"/> when the seal had already been
	/// released by the time the refusal was reported.
	/// </value>
	public Guid? ErasureRequestId { get; init; }

	/// <summary>
	/// Creates the refusal raised while a seal is held.
	/// </summary>
	/// <param name="erasureRequestId">The erasure request holding the seal, when known.</param>
	/// <returns>The exception to throw.</returns>
	public static SubjectSealedForErasureException Sealed(Guid? erasureRequestId) =>
		new(erasureRequestId is { } id
			? $"A key cannot be provisioned for this data subject: erasure request '{id}' has sealed the subject "
				+ "while it destroys the subject's keys. Nothing was created. Retry shortly; if the refusal "
				+ "persists, that erasure stopped before finishing and clears the seal when it is executed again."
			: "A key cannot be provisioned for this data subject: an erasure has sealed the subject while it "
				+ "destroys the subject's keys. Nothing was created. Retry shortly.")
		{
			ErasureRequestId = erasureRequestId,
		};

	/// <summary>
	/// Creates the refusal raised when an erasure sealed the subject after the provisioning began.
	/// </summary>
	/// <param name="erasureRequestId">The erasure request holding the seal, when one is still held.</param>
	/// <returns>The exception to throw.</returns>
	public static SubjectSealedForErasureException Overtaken(Guid? erasureRequestId) =>
		new("An erasure sealed this data subject while its key was being provisioned, so the key was not "
			+ "returned and nothing was encrypted under it. Retry.")
		{
			ErasureRequestId = erasureRequestId,
		};
}
