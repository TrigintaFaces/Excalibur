// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Validation;
using Excalibur.Dispatch.Validation.Context;

namespace Excalibur.Dispatch.Tests.Messaging.Validation.Context;

/// <summary>
/// Unit tests for <see cref="ContextValidationResult"/>.
/// </summary>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Core)]
public sealed class ContextValidationResultShould
{
	[Fact]
	public void HaveNoReasonFieldsOrDetails_WhenValid()
	{
		// Arrange & Act
		var result = ContextValidationResult.Success();

		// Assert
		result.IsValid.ShouldBeTrue();
		result.FailureReason.ShouldBe(string.Empty);
		result.MissingFields.ShouldBeEmpty();
		result.CorruptedFields.ShouldBeEmpty();
		result.Details.ShouldBeEmpty();
		result.Severity.ShouldBe(ValidationSeverity.Info);
	}

	[Fact]
	public void StampTheMomentItWasProduced()
	{
		// Arrange
		var before = DateTimeOffset.UtcNow;

		// Act
		var result = ContextValidationResult.Failure("Missing required field");
		var after = DateTimeOffset.UtcNow;

		// Assert
		result.ValidationTimestamp.ShouldBeGreaterThanOrEqualTo(before);
		result.ValidationTimestamp.ShouldBeLessThanOrEqualTo(after);
	}

	// The arms that stood here set IsValid, FailureReason, the field lists, the details, the timestamp
	// and the severity on a result after it was built, which is how "valid, with a failure reason" could
	// be produced. Those members are no longer assignable; what replaces the arms is that a valid result
	// cannot be given a problem afterwards either, and that an invalid one cannot be built without a reason.
	[Fact]
	public void RefuseAProblemAddedToAValidResult()
	{
		var result = ContextValidationResult.Success();

		Should.Throw<NotSupportedException>(() => result.MissingFields.Add("CorrelationId"));
		Should.Throw<NotSupportedException>(() => result.CorruptedFields.Add("Timestamp"));
		Should.Throw<NotSupportedException>(() => result.Details["validatorName"] = "ContextValidator");
		result.IsValid.ShouldBeTrue();
		result.MissingFields.ShouldBeEmpty();
		result.CorruptedFields.ShouldBeEmpty();
		result.Details.ShouldBeEmpty();
	}

	[Theory]
	[InlineData(null)]
	[InlineData("")]
	[InlineData("   ")]
	public void RefuseAFailureWithoutAReason(string? reason)
	{
		var details = new Dictionary<string, object?>(StringComparer.Ordinal);

		Should.Throw<ArgumentException>(() => ContextValidationResult.Failure(reason!));
		Should.Throw<ArgumentException>(() => ContextValidationResult.FailureWithFields(reason!, ["Field1"]));
		Should.Throw<ArgumentException>(() => ContextValidationResult.FailureWithDetails(
			reason!, ["Field1"], null, details, ValidationSeverity.Error));
	}

	[Fact]
	public void CarryMissingAndCorruptedFields_WhenInvalid()
	{
		var result = ContextValidationResult.FailureWithFields(
			"Fields are wrong",
			missingFields: ["CorrelationId", "MessageId"],
			corruptedFields: ["Timestamp", "Version"],
			ValidationSeverity.Critical);

		result.IsValid.ShouldBeFalse();
		result.FailureReason.ShouldBe("Fields are wrong");
		result.MissingFields.ShouldBe(["CorrelationId", "MessageId"]);
		result.CorruptedFields.ShouldBe(["Timestamp", "Version"]);
		result.Severity.ShouldBe(ValidationSeverity.Critical);
	}

	[Fact]
	public void Success_CreatesValidResult()
	{
		// Act
		var result = ContextValidationResult.Success();

		// Assert
		result.IsValid.ShouldBeTrue();
		result.Severity.ShouldBe(ValidationSeverity.Info);
		result.FailureReason.ShouldBe(string.Empty);
		result.MissingFields.ShouldBeEmpty();
		result.CorruptedFields.ShouldBeEmpty();
	}

	[Fact]
	public void Failure_CreatesInvalidResult()
	{
		// Arrange
		const string reason = "Context is missing required fields";

		// Act
		var result = ContextValidationResult.Failure(reason);

		// Assert
		result.IsValid.ShouldBeFalse();
		result.FailureReason.ShouldBe(reason);
		result.Severity.ShouldBe(ValidationSeverity.Error);
	}

	[Theory]
	[InlineData(ValidationSeverity.Info)]
	[InlineData(ValidationSeverity.Warning)]
	[InlineData(ValidationSeverity.Error)]
	[InlineData(ValidationSeverity.Critical)]
	public void Failure_AcceptsCustomSeverity(ValidationSeverity severity)
	{
		// Act
		var result = ContextValidationResult.Failure("Test failure", severity);

		// Assert
		result.IsValid.ShouldBeFalse();
		result.Severity.ShouldBe(severity);
	}

	[Fact]
	public void FailureWithFields_IncludesMissingFields()
	{
		// Arrange
		var missingFields = new[] { "Field1", "Field2" };

		// Act
		var result = ContextValidationResult.FailureWithFields(
			"Validation failed",
			missingFields: missingFields);

		// Assert
		result.IsValid.ShouldBeFalse();
		result.MissingFields.Count.ShouldBe(2);
		result.MissingFields.ShouldContain("Field1");
		result.MissingFields.ShouldContain("Field2");
	}

	[Fact]
	public void FailureWithFields_IncludesCorruptedFields()
	{
		// Arrange
		var corruptedFields = new[] { "Corrupt1", "Corrupt2" };

		// Act
		var result = ContextValidationResult.FailureWithFields(
			"Validation failed",
			corruptedFields: corruptedFields);

		// Assert
		result.IsValid.ShouldBeFalse();
		result.CorruptedFields.Count.ShouldBe(2);
		result.CorruptedFields.ShouldContain("Corrupt1");
		result.CorruptedFields.ShouldContain("Corrupt2");
	}

	[Fact]
	public void FailureWithFields_IncludesBothFieldTypes()
	{
		// Arrange
		var missingFields = new[] { "Missing1" };
		var corruptedFields = new[] { "Corrupted1", "Corrupted2" };

		// Act
		var result = ContextValidationResult.FailureWithFields(
			"Multiple issues found",
			missingFields: missingFields,
			corruptedFields: corruptedFields,
			severity: ValidationSeverity.Critical);

		// Assert
		result.IsValid.ShouldBeFalse();
		result.FailureReason.ShouldBe("Multiple issues found");
		result.MissingFields.Count.ShouldBe(1);
		result.CorruptedFields.Count.ShouldBe(2);
		result.Severity.ShouldBe(ValidationSeverity.Critical);
	}

	[Fact]
	public void FailureWithFields_HandlesNullMissingFields()
	{
		// Act
		var result = ContextValidationResult.FailureWithFields(
			"Validation failed",
			missingFields: null);

		// Assert
		result.MissingFields.ShouldBeEmpty();
	}

	[Fact]
	public void FailureWithFields_HandlesNullCorruptedFields()
	{
		// Act
		var result = ContextValidationResult.FailureWithFields(
			"Validation failed",
			corruptedFields: null);

		// Assert
		result.CorruptedFields.ShouldBeEmpty();
	}

	[Fact]
	public void FailureWithFields_DefaultsToErrorSeverity()
	{
		// Act
		var result = ContextValidationResult.FailureWithFields("Test");

		// Assert
		result.Severity.ShouldBe(ValidationSeverity.Error);
	}

	[Fact]
	public void CarryEverythingAFailureCanState_ThroughFailureWithDetails()
	{
		// Arrange & Act
		var result = ContextValidationResult.FailureWithDetails(
			"Custom failure",
			missingFields: ["Field1"],
			corruptedFields: ["Field2"],
			new Dictionary<string, object?>(StringComparer.Ordinal) { ["key"] = "value" },
			ValidationSeverity.Warning);

		// Assert
		result.IsValid.ShouldBeFalse();
		result.FailureReason.ShouldBe("Custom failure");
		result.Severity.ShouldBe(ValidationSeverity.Warning);
		result.MissingFields.ShouldContain("Field1");
		result.CorruptedFields.ShouldContain("Field2");
		result.Details["key"].ShouldBe("value");
	}
}
