// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Dispatch.Validation.Context;

/// <summary>
/// Result of context validation containing details about any issues found.
/// </summary>
/// <remarks>
/// A result is produced only by <see cref="Success" />, <see cref="Failure" />,
/// <see cref="FailureWithFields" /> and <see cref="FailureWithDetails" />. A valid result carries no
/// failure reason and no missing or corrupted field; an invalid one always says why. There is no public
/// constructor and no settable member, so no other combination can be built.
/// </remarks>
public sealed class ContextValidationResult
{
	private static readonly IDictionary<string, object?> NoDetails =
		System.Collections.ObjectModel.ReadOnlyDictionary<string, object?>.Empty;

	private ContextValidationResult(
		bool isValid,
		string failureReason,
		IList<string> missingFields,
		IList<string> corruptedFields,
		IDictionary<string, object?> details,
		ValidationSeverity severity)
	{
		IsValid = isValid;
		FailureReason = failureReason;
		MissingFields = missingFields;
		CorruptedFields = corruptedFields;
		Details = details;
		Severity = severity;
		ValidationTimestamp = DateTimeOffset.UtcNow;
	}

	/// <summary>
	/// Gets a value indicating whether the context validation was successful.
	/// </summary>
	/// <value> The current <see cref="IsValid" /> value. </value>
	public bool IsValid { get; }

	/// <summary>
	/// Gets the reason for validation failure.
	/// </summary>
	/// <value> The reason, never empty for an invalid result; an empty string for a valid one. </value>
	public string FailureReason { get; }

	/// <summary>
	/// Gets the list of missing required fields.
	/// </summary>
	/// <value> The missing fields. Empty, and not modifiable, for a valid result. </value>
	public IList<string> MissingFields { get; }

	/// <summary>
	/// Gets the list of fields detected as corrupted.
	/// </summary>
	/// <value> The corrupted fields. Empty, and not modifiable, for a valid result. </value>
	public IList<string> CorruptedFields { get; }

	/// <summary>
	/// Gets additional validation details.
	/// </summary>
	/// <value>
	/// Additional validation details. Empty, and not modifiable, unless supplied through
	/// <see cref="FailureWithDetails" />.
	/// </value>
	public IDictionary<string, object?> Details { get; }

	/// <summary>
	/// Gets the timestamp when validation was performed.
	/// </summary>
	/// <value> The moment the result was produced. </value>
	public DateTimeOffset ValidationTimestamp { get; }

	/// <summary>
	/// Gets the severity of the validation issue.
	/// </summary>
	/// <value> The current <see cref="Severity" /> value. </value>
	public ValidationSeverity Severity { get; }

	/// <summary>
	/// Creates a successful validation result.
	/// </summary>
	/// <returns> A successful validation result. </returns>
	public static ContextValidationResult Success() =>
		new(isValid: true, string.Empty, Array.Empty<string>(), Array.Empty<string>(), NoDetails, ValidationSeverity.Info);

	/// <summary>
	/// Creates a failed validation result.
	/// </summary>
	/// <param name="reason"> The reason for failure. </param>
	/// <param name="severity"> The severity of the issue. </param>
	/// <returns> A failed validation result. </returns>
	/// <exception cref="ArgumentException"> Thrown when <paramref name="reason" /> is null, empty or whitespace. </exception>
	public static ContextValidationResult Failure(string reason, ValidationSeverity severity = ValidationSeverity.Error)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(reason);
		return new(isValid: false, reason, [], [], NoDetails, severity);
	}

	/// <summary>
	/// Creates a failed validation result with field details.
	/// </summary>
	/// <param name="reason"> The reason for failure. </param>
	/// <param name="missingFields"> List of missing fields. </param>
	/// <param name="corruptedFields"> List of corrupted fields. </param>
	/// <param name="severity"> The severity of the issue. </param>
	/// <returns> A failed validation result with field details. </returns>
	/// <exception cref="ArgumentException"> Thrown when <paramref name="reason" /> is null, empty or whitespace. </exception>
	public static ContextValidationResult FailureWithFields(
		string reason,
		IEnumerable<string>? missingFields = null,
		IEnumerable<string>? corruptedFields = null,
		ValidationSeverity severity = ValidationSeverity.Error)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(reason);
		return new(isValid: false, reason, missingFields?.ToList() ?? [], corruptedFields?.ToList() ?? [], NoDetails, severity);
	}

	/// <summary>
	/// Creates a failed validation result with field details and additional diagnostic details.
	/// </summary>
	/// <param name="reason"> The reason for failure. </param>
	/// <param name="missingFields"> List of missing fields, or <see langword="null" /> for none. </param>
	/// <param name="corruptedFields"> List of corrupted fields, or <see langword="null" /> for none. </param>
	/// <param name="details"> Additional diagnostic details. The dictionary is used as given, not copied. </param>
	/// <param name="severity"> The severity of the issue. </param>
	/// <returns> A failed validation result carrying <paramref name="details" />. </returns>
	/// <exception cref="ArgumentException"> Thrown when <paramref name="reason" /> is null, empty or whitespace. </exception>
	/// <exception cref="ArgumentNullException"> Thrown when <paramref name="details" /> is null. </exception>
	public static ContextValidationResult FailureWithDetails(
		string reason,
		IEnumerable<string>? missingFields,
		IEnumerable<string>? corruptedFields,
		IDictionary<string, object?> details,
		ValidationSeverity severity)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(reason);
		ArgumentNullException.ThrowIfNull(details);
		return new(isValid: false, reason, missingFields?.ToList() ?? [], corruptedFields?.ToList() ?? [], details, severity);
	}
}
