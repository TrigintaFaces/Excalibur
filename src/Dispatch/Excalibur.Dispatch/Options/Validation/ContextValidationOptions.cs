// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using Excalibur.Dispatch.Validation.Context;

namespace Excalibur.Dispatch.Options.Validation;

/// <summary>
/// Configuration options for context validation middleware.
/// </summary>
public sealed class ContextValidationOptions
{
	/// <summary>
	/// Gets or sets the validation mode.
	/// </summary>
	/// <remarks> Strict mode rejects messages with invalid context. Lenient mode logs warnings but continues processing. </remarks>
	/// <value>The current <see cref="Mode"/> value.</value>
	public ValidationMode Mode { get; set; } = ValidationMode.Lenient;

	/// <summary>
	/// Gets the toggles controlling which context validation checks are performed.
	/// </summary>
	/// <value>The current <see cref="Checks"/> value.</value>
	public ContextValidationChecksOptions Checks { get; init; } = new();

	/// <summary>
	/// Gets the list of required field names.
	/// </summary>
	/// <remarks> These fields must be present and non-null for validation to pass. </remarks>
	/// <value>The current <see cref="RequiredFields"/> value.</value>
	public List<string> RequiredFields { get; init; } = ["MessageId", "MessageType"];

	/// <summary>
	/// Gets the list of fields that require special validation.
	/// </summary>
	/// <remarks> Maps field names to validation rules. </remarks>
	/// <value>
	/// The list of fields that require special validation.
	/// </value>
	public IDictionary<string, FieldValidationRule> FieldValidationRules { get; init; } = new Dictionary<string, FieldValidationRule>(StringComparer.Ordinal);

	/// <summary>
	/// Gets or sets a value indicating whether each detail of a validation failure is logged.
	/// </summary>
	/// <remarks>
	/// A failed validation is always logged once, with the missing and corrupted field names. When this is on,
	/// every detail the validators recorded is logged as well, one entry per detail. A detail can contain the
	/// value of the offending field, so turn this off where those values must stay out of the log.
	/// </remarks>
	/// <value><see langword="true"/> to log each failure detail; otherwise, <see langword="false"/>. Default is <see langword="true"/>.</value>
	public bool EnableDetailedDiagnostics { get; set; } = true;

	/// <summary>
	/// Gets or sets the maximum allowed age for a message context.
	/// </summary>
	/// <remarks> Messages older than this are considered potentially corrupted. </remarks>
	/// <value>
	/// The maximum allowed age for a message context.
	/// </value>
	public TimeSpan? MaxMessageAge { get; set; } = TimeSpan.FromDays(1);

	/// <summary>
	/// Gets custom validation extensions.
	/// </summary>
	/// <remarks> Allows adding custom validation logic through configuration. </remarks>
	/// <value>The current <see cref="CustomValidatorTypes"/> value.</value>
	public List<Type> CustomValidatorTypes { get; init; } = [];
}
