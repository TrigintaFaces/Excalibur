// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.EventSourcing;

/// <summary>
/// The exception thrown when an aggregate is loaded from a stream that exists and has been erased.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why a load throws.</b> An erased stream still holds its event rows as tombstones, so the aggregate is
/// neither absent nor reconstructible. Returning <see langword="null"/> would say it never existed, and a
/// caller that then created it again would be refused at append with a conflict that names the wrong cause.
/// Returning an empty aggregate would let a caller that only null-checks read fabricated state as real and run
/// a decision against it. Neither is true, so the load refuses.
/// </para>
/// <para>
/// <b>It carries no identifiers by design.</b> The type is the whole signal: a caller that needs to know
/// catches it. The message names no aggregate and no subject, so that neither a surfaced exception message nor
/// a log line built from one can disclose which subject was erased. A catch site that logs its own identifier
/// beside this exception pairs them again; do not.
/// </para>
/// <para>
/// <b>What the caller should do.</b> Treat the aggregate as gone. Do not retry: the stream stays erased, and
/// every later load of it throws again. A host that needs to ask without loading can use the event store's
/// erasure capability.
/// </para>
/// </remarks>
public sealed class ErasedStreamException : InvalidOperationException
{
	private const string DefaultMessage =
		"The requested stream exists and has been erased. No aggregate was loaded. "
		+ "Treat the aggregate as gone; retrying the load will not succeed.";

	/// <summary>
	/// Initializes a new instance of the <see cref="ErasedStreamException"/> class with the defined,
	/// identifier-free message.
	/// </summary>
	public ErasedStreamException()
		: base(DefaultMessage)
	{
	}

	/// <summary>
	/// Initializes a new instance of the <see cref="ErasedStreamException"/> class.
	/// </summary>
	/// <param name="message">
	/// The message. Callers within the framework use the parameterless constructor; this overload exists for the
	/// exception contract and MUST NOT be passed an aggregate identifier or a subject identifier.
	/// </param>
	public ErasedStreamException(string? message)
		: base(message)
	{
	}

	/// <summary>
	/// Initializes a new instance of the <see cref="ErasedStreamException"/> class.
	/// </summary>
	/// <param name="message">The message. MUST NOT be passed an aggregate identifier or a subject identifier.</param>
	/// <param name="innerException">The inner exception.</param>
	public ErasedStreamException(string? message, Exception? innerException)
		: base(message, innerException)
	{
	}
}
