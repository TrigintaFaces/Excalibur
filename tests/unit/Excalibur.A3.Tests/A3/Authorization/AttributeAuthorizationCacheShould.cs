// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.A3.Authorization;

namespace Excalibur.Tests.A3.Authorization;

/// <summary>
/// Unit tests for <see cref="AttributeAuthorizationCache"/>.
/// Tests T405.2 scenarios: attribute caching, property extraction, and inheritance behavior.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Authorization")]
public sealed class AttributeAuthorizationCacheShould
{
	private readonly AttributeAuthorizationCache _cache = new();

	#region Test Message Types

	private class MessageWithNoAttribute { }

	[RequirePermission("single.permission")]
	private class MessageWithSingleAttribute { }

	[RequirePermission("first.permission")]
	[RequirePermission("second.permission")]
	private class MessageWithMultipleAttributes { }

	[RequirePermission("base.permission")]
	private class BaseMessage { }

	private class DerivedMessage : BaseMessage { }

	[RequirePermission("derived.permission")]
	private class DerivedMessageWithOwnAttribute : BaseMessage { }

	#endregion

	#region GetAttributes Tests

	[Fact]
	public void GetAttributes_ReturnEmptyArray_ForTypeWithoutAttribute()
	{
		// Act
		var attrs = _cache.GetAttributes(typeof(MessageWithNoAttribute));

		// Assert
		_ = attrs.ShouldNotBeNull();
		attrs.ShouldBeEmpty();
	}

	[Fact]
	public void GetAttributes_ReturnSingleAttribute()
	{
		// Act
		var attrs = _cache.GetAttributes(typeof(MessageWithSingleAttribute));

		// Assert
		attrs.Length.ShouldBe(1);
		attrs[0].Permission.ShouldBe("single.permission");
	}

	[Fact]
	public void GetAttributes_ReturnMultipleAttributes()
	{
		// Act
		var attrs = _cache.GetAttributes(typeof(MessageWithMultipleAttributes));

		// Assert
		attrs.Length.ShouldBe(2);
		attrs.Select(a => a.Permission).ShouldContain("first.permission");
		attrs.Select(a => a.Permission).ShouldContain("second.permission");
	}

	[Fact]
	public void GetAttributes_CacheResults_PerType()
	{
		// Act - First call
		var attrs1 = _cache.GetAttributes(typeof(MessageWithSingleAttribute));

		// Act - Second call
		var attrs2 = _cache.GetAttributes(typeof(MessageWithSingleAttribute));

		// Assert - Should return same array instance (cached)
		ReferenceEquals(attrs1, attrs2).ShouldBeTrue();
	}

	[Fact]
	public void GetAttributes_RespectInheritance()
	{
		// Act - DerivedMessage has no attribute but inherits from BaseMessage
		var attrs = _cache.GetAttributes(typeof(DerivedMessage));

		// Assert
		attrs.Length.ShouldBe(1);
		attrs[0].Permission.ShouldBe("base.permission");
	}

	[Fact]
	public void GetAttributes_CombineInheritedAndOwnAttributes()
	{
		// Act - DerivedMessageWithOwnAttribute has own attribute AND inherits from BaseMessage
		var attrs = _cache.GetAttributes(typeof(DerivedMessageWithOwnAttribute));

		// Assert - Should have both base and derived permissions
		attrs.Length.ShouldBe(2);
		attrs.Select(a => a.Permission).ShouldContain("base.permission");
		attrs.Select(a => a.Permission).ShouldContain("derived.permission");
	}

	[Fact]
	public void GetAttributes_ThrowArgumentNullException_WhenMessageTypeIsNull()
	{
		// Act & Assert
		_ = Should.Throw<ArgumentNullException>(() => _cache.GetAttributes(null!));
	}

	#endregion

	#region HasAttributes Tests

	[Fact]
	public void HasAttributes_ReturnFalse_ForTypeWithoutAttribute()
	{
		// Act
		var result = _cache.HasAttributes(typeof(MessageWithNoAttribute));

		// Assert
		result.ShouldBeFalse();
	}

	[Fact]
	public void HasAttributes_ReturnTrue_ForTypeWithAttribute()
	{
		// Act
		var result = _cache.HasAttributes(typeof(MessageWithSingleAttribute));

		// Assert
		result.ShouldBeTrue();
	}

	#endregion
}
