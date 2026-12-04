using Excalibur.Dispatch.Serialization;
using Excalibur.Dispatch.Validation;

namespace Excalibur.Dispatch.Tests.Serialization;

/// <summary>
/// Unit tests for serializable DTO types: SerializableAuthorizationResult,
/// SerializableCausationId, SerializableCorrelationId, SerializableTenantId,
/// and SerializableValidationResult.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
public sealed class SerializableTypesShould : UnitTestBase
{
	// SerializableAuthorizationResult

	[Fact]
	public void AuthorizationResult_Authorized_ReturnsIsAuthorizedTrue()
	{
		// Act
		var result = SerializableAuthorizationResult.Authorized();

		// Assert
		result.IsAuthorized.ShouldBeTrue();
		result.FailureMessage.ShouldBeNull();
	}

	[Fact]
	public void AuthorizationResult_Unauthorized_ReturnsIsAuthorizedFalse()
	{
		// Act
		var result = SerializableAuthorizationResult.Unauthorized("Access denied");

		// Assert
		result.IsAuthorized.ShouldBeFalse();
		result.FailureMessage.ShouldBe("Access denied");
	}

	[Fact]
	public void AuthorizationResult_InitProperties_Work()
	{
		// Act
		var result = new SerializableAuthorizationResult
		{
			IsAuthorized = true,
			FailureMessage = "msg",
		};

		// Assert
		result.IsAuthorized.ShouldBeTrue();
		result.FailureMessage.ShouldBe("msg");
	}

	// SerializableCausationId and SerializableCorrelationId are gone, and their arms with them. Both
	// existed "for AOT compatibility" and neither was ever in a JsonSerializerContext — DispatchJsonContext
	// carries 25 JsonSerializable attributes and names neither — so they provided no AOT path. They had no
	// production consumer; these arms were the only thing exercising them. CorrelationId and CausationId
	// in Excalibur.Dispatch now carry string values and serialize directly.

	// SerializableTenantId

	[Fact]
	public void TenantId_Create_WithNoArgs_ReturnsEmpty()
	{
		// Act
		var id = SerializableTenantId.Create();

		// Assert
		id.Value.ShouldBe(string.Empty);
	}

	[Fact]
	public void TenantId_Create_WithValue_UsesProvidedValue()
	{
		// Act
		var id = SerializableTenantId.Create("tenant-abc");

		// Assert
		id.Value.ShouldBe("tenant-abc");
	}

	[Fact]
	public void TenantId_Create_WithNull_ReturnsEmpty()
	{
		// Act
		var id = SerializableTenantId.Create(null);

		// Assert
		id.Value.ShouldBe(string.Empty);
	}

	[Fact]
	public void TenantId_SetValueNull_SetsEmpty()
	{
		// Arrange
		var id = new SerializableTenantId { Value = "test" };

		// Act
		id.Value = null!;

		// Assert
		id.Value.ShouldBe(string.Empty);
	}

	[Fact]
	public void TenantId_ToString_ReturnsValue()
	{
		// Arrange
		var id = SerializableTenantId.Create("my-tenant");

		// Act & Assert
		id.ToString().ShouldBe("my-tenant");
	}

	// SerializableValidationResult

	[Fact]
	public void ValidationResult_Success_IsValid()
	{
		// Act
		var result = SerializableValidationResult.Success();

		// Assert
		result.IsValid.ShouldBeTrue();
		result.Errors.ShouldBeEmpty();
	}

	[Fact]
	public void ValidationResult_Failed_IsNotValid()
	{
		// Act
		var result = SerializableValidationResult.Failed("error1", "error2");

		// Assert
		result.IsValid.ShouldBeFalse();
		result.Errors.Count.ShouldBe(2);
	}

	[Fact]
	public void ValidationResult_SetErrorsNull_ReturnsEmpty()
	{
		// Arrange
		var result = new SerializableValidationResult();

		// Act
		result.Errors = null!;

		// Assert
		result.Errors.ShouldNotBeNull();
		result.Errors.ShouldBeEmpty();
	}

	[Fact]
	public void ValidationResult_InterfaceFailed_ReturnsIValidationResult()
	{
		// Act
		IValidationResult result = SerializableValidationResult.Failed("err");

		// Assert
		result.IsValid.ShouldBeFalse();
	}

	[Fact]
	public void ValidationResult_InterfaceSuccess_ReturnsIValidationResult()
	{
		// Act
		IValidationResult result = SerializableValidationResult.Success();

		// Assert
		result.IsValid.ShouldBeTrue();
	}
}
