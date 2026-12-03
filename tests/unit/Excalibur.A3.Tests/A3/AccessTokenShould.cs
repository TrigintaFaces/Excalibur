// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.A3;
using Excalibur.A3.Authentication;
using Excalibur.Dispatch;

using FakeItEasy;

namespace Excalibur.Tests.A3;

/// <summary>
/// Unit tests for <see cref="AccessToken"/> class.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "A3")]
public sealed class AccessTokenShould : UnitTestBase
{
	[Fact]
	public void CreateFromValues_WithValidUserAndTenant()
	{
		// Arrange
		var userId = "user-123";
		var tenantId = "tenant-456";

		// Act
		var token = AccessToken.FromValues(userId, tenantId);

		// Assert
		((IAccessToken)token).UserId.ShouldBe(userId);
		token.TenantId.ShouldBe(tenantId);
	}

	/// <summary>
	/// A null user id means "no identity", which is the anonymous state the token already models -- not
	/// an error.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <b>This arm replaces one that asserted the defect as the requirement.</b> It read
	/// <c>ThrowDomainException_WhenNullUserIdPassedToFromValues</c>, and its own comment called the
	/// behaviour a bug: the factory kept the null for the authentication token and substituted
	/// <c>string.Empty</c> for the policy, so the constructor's consistency guard compared the two and
	/// threw. The parameter is declared <c>string?</c>, so every null call violated a signature that
	/// promised to accept it.
	/// </para>
	/// <para>
	/// <b>What decided the fix is that the destination state already existed.</b>
	/// <c>FromValues("", tenantId)</c> has always returned a working anonymous token and a sibling arm
	/// already asserts it, so routing null to that same state adds no new behaviour -- it stops a second
	/// spelling of an absent identity from being the only one that throws. Three spellings reached here
	/// (null, "", "   ") and only one failed, with nothing in the signature predicting the split.
	/// </para>
	/// <para>
	/// <b>The null is PRESERVED rather than normalised</b>, which is the part worth protecting: an empty
	/// user id and an absent one stay distinguishable through both interfaces. Substituting
	/// <c>string.Empty</c> would make the two indistinguishable and fabricate a definite value for an
	/// unknown one.
	/// </para>
	/// </remarks>
	[Fact]
	public void ReturnAnonymousToken_WhenUserIdIsNull()
	{
		// Act -- must not throw.
		var token = AccessToken.FromValues(null, "tenant-456");

		// The anonymous state, which is what "no identity" means here.
		token.IsAnonymous().ShouldBeTrue(
			"a caller with no user id is anonymous, which this token already models for an empty id");
		token.IsAuthenticated().ShouldBeFalse(
			"an absent identity cannot be authenticated; reporting otherwise would authenticate nobody");

		// ABSENCE IS PRESERVED, not coerced to a definite value. This used to assert the same thing
		// through TWO interfaces, because the token carried an authorization policy whose own UserId had
		// to agree with the authentication token's -- a constructor guard compared them and the factory
		// used to disagree with itself. The policy is gone from this type, so there is one source and
		// nothing to disagree; what the arm protects is unchanged and is asserted here.
		((IAuthenticationToken)token).UserId.ShouldBeNull(
			"normalising the null would make an empty user id and an absent one indistinguishable");

		// And the non-nullable facade still coerces, which is a SEPARATE and deliberate contract: a
		// caller asking IAccessToken for a user id gets a string, not a null.
		((IAccessToken)token).UserId.ShouldBe(
			string.Empty,
			"the IAccessToken facade narrows UserId to non-nullable, so an absent id reads as empty "
			+ "THROUGH THAT INTERFACE while staying null through the authentication contract");

		token.TenantId.ShouldBe("tenant-456");
	}

	[Fact]
	public void BeAuthenticated_WhenUserIdProvided()
	{
		// Arrange
		var token = AccessToken.FromValues("user-123", "tenant-456");

		// Act & Assert
		token.IsAuthenticated().ShouldBeTrue();
		token.IsAnonymous().ShouldBeFalse();
	}

	[Fact]
	public void BeAnonymous_WhenUserIdIsEmptyString()
	{
		// An EMPTY user id, which is a different input from an absent one and is why both are covered.
		// This comment used to read "use empty string since null throws DomainException" -- null no
		// longer throws, and the null case has its own arm. Empty is still worth its own arm because
		// the two must stay distinguishable: UserId is "" here and null there.
		var token = AccessToken.FromValues("", "tenant-456");

		// Act & Assert
		token.IsAnonymous().ShouldBeTrue();
		token.IsAuthenticated().ShouldBeFalse();
	}

	[Fact]
	public void BeAnonymous_WhenUserIdIsEmpty()
	{
		// Arrange
		var token = AccessToken.FromValues("", "tenant-456");

		// Act & Assert
		token.IsAnonymous().ShouldBeTrue();
	}

	[Fact]
	public void BeAnonymous_WhenUserIdIsWhitespace()
	{
		// Arrange
		var token = AccessToken.FromValues("   ", "tenant-456");

		// Act & Assert
		token.IsAnonymous().ShouldBeTrue();
	}

	[Fact]
	public void HaveCorrectAuthenticationState_WhenAuthenticated()
	{
		// Arrange
		var token = AccessToken.FromValues("user-123", "tenant-456");

		// Act & Assert
		token.AuthenticationState.ShouldBe(AuthenticationState.Authenticated);
	}

	[Fact]
	public void HaveCorrectAuthenticationState_WhenAnonymous()
	{
		// An EMPTY user id, which is a different input from an absent one and is why both are covered.
		// This comment used to read "use empty string since null throws DomainException" -- null no
		// longer throws, and the null case has its own arm. Empty is still worth its own arm because
		// the two must stay distinguishable: UserId is "" here and null there.
		var token = AccessToken.FromValues("", "tenant-456");

		// Act & Assert
		token.AuthenticationState.ShouldBe(AuthenticationState.Anonymous);
	}

	[Fact]
	public void ThrowArgumentNullException_WhenAuthenticationTokenIsNull()
	{
		// Arrange
		var tenantContext = A.Fake<ITenantContext>();

		// Act & Assert
		Should.Throw<ArgumentNullException>(() => new AccessToken(null!, tenantContext));
	}

	[Fact]
	public void AllowSettingJwt()
	{
		// Arrange
		var token = AccessToken.FromValues("user-123", "tenant-456");
		var jwt = "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9...";

		// Act
		token.Jwt = jwt;

		// Assert
		token.Jwt.ShouldBe(jwt);
	}

	[Fact]
	public void HaveNullClaims_WithBasicToken()
	{
		// Arrange
		var token = AccessToken.FromValues("user-123", "tenant-456");

		// Assert
		token.Claims.ShouldBeNull();
	}

	[Fact]
	public void HaveNullFirstName_WithBasicToken()
	{
		// Arrange
		var token = AccessToken.FromValues("user-123", "tenant-456");

		// Assert
		token.FirstName.ShouldBeNull();
	}

	[Fact]
	public void HaveNullLastName_WithBasicToken()
	{
		// Arrange
		var token = AccessToken.FromValues("user-123", "tenant-456");

		// Assert
		token.LastName.ShouldBeNull();
	}

	[Fact]
	public void HaveEmptyFullName_WithBasicToken()
	{
		// Arrange
		var token = AccessToken.FromValues("user-123", "tenant-456");

		// Assert
		token.FullName.ShouldBe(string.Empty);
	}

	[Fact]
	public void HaveNullLogin_WithBasicToken()
	{
		// Arrange
		var token = AccessToken.FromValues("user-123", "tenant-456");

		// Assert
		token.Login.ShouldBeNull();
	}
}
