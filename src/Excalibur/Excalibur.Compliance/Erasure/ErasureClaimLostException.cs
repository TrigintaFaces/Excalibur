// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Compliance.Erasure;

/// <summary>
/// Raised inside an erasure run when a store write is refused because another instance now holds the request.
/// </summary>
/// <remarks>
/// Internal control flow, never surfaced to a caller as an exception: the executor converts it into
/// <see cref="ErasureExecutionOutcome.Superseded"/>. It is an exception rather than a return value because the
/// one thing a superseded run must not do is carry on to its next key, and the destruction loop's own handlers
/// are written to carry on.
/// </remarks>
[System.Diagnostics.CodeAnalysis.SuppressMessage(
	"Design",
	"CA1064:Exceptions should be public",
	Justification = "An internal control signal caught by the erasure executor; it never crosses the service boundary.")]
internal sealed class ErasureClaimLostException : Exception
{
	public ErasureClaimLostException()
	{
	}

	public ErasureClaimLostException(string message)
		: base(message)
	{
	}

	public ErasureClaimLostException(string message, Exception innerException)
		: base(message, innerException)
	{
	}

	/// <summary>Gets or sets the number of keys the run destroyed and recorded before it lost the request.</summary>
	public int KeysDestroyed { get; set; }
}
