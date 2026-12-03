// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.A3.Governance.SeparationOfDuties;

/// <summary>
/// The exception thrown when a grant write is refused because the grant would violate a separation-of-duties
/// policy at or above the configured enforcement severity.
/// </summary>
/// <remarks>
/// Thrown by the grant store registered with separation-of-duties enforcement, before the grant is written. No
/// grant is written when it is thrown.
/// </remarks>
public sealed class SoDViolationException : InvalidOperationException
{
	/// <summary>
	/// Initializes a new instance of the <see cref="SoDViolationException"/> class.
	/// </summary>
	public SoDViolationException()
	{
	}

	/// <summary>
	/// Initializes a new instance of the <see cref="SoDViolationException"/> class with a message.
	/// </summary>
	/// <param name="message">The message that describes the refusal.</param>
	public SoDViolationException(string message)
		: base(message)
	{
	}

	/// <summary>
	/// Initializes a new instance of the <see cref="SoDViolationException"/> class with a message and an inner exception.
	/// </summary>
	/// <param name="message">The message that describes the refusal.</param>
	/// <param name="innerException">The exception that caused this one.</param>
	public SoDViolationException(string message, Exception innerException)
		: base(message, innerException)
	{
	}

	/// <summary>
	/// Initializes a new instance of the <see cref="SoDViolationException"/> class with the conflicts that refused the grant.
	/// </summary>
	/// <param name="message">The message that describes the refusal.</param>
	/// <param name="conflicts">The conflicts at or above the enforcement severity.</param>
	public SoDViolationException(string message, IReadOnlyList<SoDConflict> conflicts)
		: base(message)
	{
		ArgumentNullException.ThrowIfNull(conflicts);
		Conflicts = conflicts;
	}

	/// <summary>
	/// Gets the conflicts at or above the enforcement severity that refused the grant.
	/// </summary>
	/// <value>The refusing conflicts; empty when the exception was constructed without them.</value>
	public IReadOnlyList<SoDConflict> Conflicts { get; } = [];
}
