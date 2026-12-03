// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using System.ComponentModel.DataAnnotations;
using System.Diagnostics.CodeAnalysis;

using Excalibur.Dispatch.Serialization;

namespace Excalibur.Dispatch.Validation.DataAnnotations;

/// <summary>
/// Validator resolver using System.ComponentModel.DataAnnotations.
/// Zero external dependencies - uses only BCL types.
/// </summary>
internal sealed class DataAnnotationsValidatorResolver : IValidatorResolver
{
	/// <inheritdoc/>
	[UnconditionalSuppressMessage(
			"Trimming",
			"IL2026:Members annotated with 'RequiresUnreferencedCodeAttribute' require dynamic access otherwise can break functionality when trimming application code",
			Justification = "Validator walks the public properties of the message's runtime type. Under trimming, every message type "
			+ "the application dispatches through a source-generated handler registration has its public properties "
			+ "rooted by that registration (DynamicDependency on its module initializer), so no validated property is "
			+ "removed; the scanning registration that could name other types is itself RequiresUnreferencedCode.")]
	public ValueTask<IValidationResult?> TryValidateAsync(
		IDispatchMessage message, IServiceProvider? requestServices = null, CancellationToken cancellationToken = default)
	{
		ArgumentNullException.ThrowIfNull(message);
		cancellationToken.ThrowIfCancellationRequested();

		var validationContext = new ValidationContext(message);
		var results = new List<System.ComponentModel.DataAnnotations.ValidationResult>();

		var isValid = Validator.TryValidateObject(
			message,
			validationContext,
			results,
			validateAllProperties: true);

		if (isValid)
		{
			return default; // No validation errors - pass through
		}

		var mappedErrors = new object[results.Count];
		var mappedCount = 0;
		for (var i = 0; i < results.Count; i++)
		{
			var result = results[i];
			if (result.ErrorMessage == null)
			{
				continue;
			}

			mappedErrors[mappedCount++] = new ValidationError(
				string.Join(", ", result.MemberNames),
				result.ErrorMessage);
		}

		if (mappedCount == mappedErrors.Length)
		{
			return new(SerializableValidationResult.Failed(mappedErrors));
		}

		var trimmedErrors = new object[mappedCount];
		Array.Copy(mappedErrors, trimmedErrors, mappedCount);
		return new(SerializableValidationResult.Failed(trimmedErrors));
	}
}
