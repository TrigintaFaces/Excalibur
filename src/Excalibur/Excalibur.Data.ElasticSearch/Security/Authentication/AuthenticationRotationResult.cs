// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


namespace Excalibur.Data.ElasticSearch.Security;

/// <summary>
/// Represents the result of an authentication credential rotation operation.
/// </summary>
/// <remarks>
/// A result is produced only by <see cref="CreateSuccess" /> and <see cref="Failure" />. A failure always
/// says what failed and never schedules a next rotation.
/// </remarks>
public sealed class AuthenticationRotationResult
{
	private AuthenticationRotationResult(bool success, string? message, DateTimeOffset? nextRotationDue)
	{
		Success = success;
		Message = message;
		RotatedAt = DateTimeOffset.UtcNow;
		NextRotationDue = nextRotationDue;
	}

	/// <summary>
	/// Gets a value indicating whether the rotation was successful.
	/// </summary>
	/// <value> True if the credential rotation completed successfully, false otherwise. </value>
	public bool Success { get; }

	/// <summary>
	/// Gets an optional message providing details about the rotation operation.
	/// </summary>
	/// <value>
	/// A descriptive message about the rotation result. Never null for a failure; null for a success
	/// that supplied none.
	/// </value>
	public string? Message { get; }

	/// <summary>
	/// Gets the timestamp when the rotation occurred.
	/// </summary>
	/// <value> The UTC timestamp of the credential rotation operation. </value>
	public DateTimeOffset RotatedAt { get; }

	/// <summary>
	/// Gets the timestamp when the next rotation should occur.
	/// </summary>
	/// <value> The UTC timestamp for the next scheduled rotation, or null if not applicable. </value>
	public DateTimeOffset? NextRotationDue { get; }

	/// <summary>
	/// Creates a successful rotation result.
	/// </summary>
	/// <param name="message"> Optional success message. </param>
	/// <param name="nextRotationDue"> Optional timestamp for next rotation. </param>
	/// <returns> A new instance representing a successful rotation. </returns>
	public static AuthenticationRotationResult CreateSuccess(string? message = null, DateTimeOffset? nextRotationDue = null)
		=> new(success: true, message, nextRotationDue);

	/// <summary>
	/// Creates a failed rotation result.
	/// </summary>
	/// <param name="message"> Error message describing the failure. </param>
	/// <returns> A new instance representing a failed rotation. </returns>
	/// <exception cref="ArgumentException"> Thrown when <paramref name="message" /> is null, empty or whitespace. </exception>
	public static AuthenticationRotationResult Failure(string message)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(message);
		return new(success: false, message, nextRotationDue: null);
	}
}
