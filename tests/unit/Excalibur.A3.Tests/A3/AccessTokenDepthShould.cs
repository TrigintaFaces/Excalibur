// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Security.Claims;

using Excalibur.A3;
using Excalibur.A3.Authentication;
using Excalibur.Dispatch;

namespace Excalibur.Tests.A3;

/// <summary>
/// Depth unit tests for <see cref="AccessToken"/> — delegation paths and full interface coverage.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "A3")]
public sealed class AccessTokenDepthShould
{

	[Fact]
	public void DelegateClaims_ToAuthenticationToken()
	{
		// Arrange
		var claims = new[] { new Claim(ClaimTypes.Name, "John") };
		var authToken = A.Fake<IAuthenticationToken>();
		var tenantContext = A.Fake<ITenantContext>();
		A.CallTo(() => authToken.UserId).Returns("user-1");
		A.CallTo(() => tenantContext.TenantId).Returns("tenant-1");
		A.CallTo(() => authToken.Claims).Returns(claims);

		var token = new AccessToken(authToken, tenantContext);

		// Act & Assert
		token.Claims.ShouldBe(claims);
	}

	[Fact]
	public void DelegateFirstName_ToAuthenticationToken()
	{
		// Arrange
		var authToken = A.Fake<IAuthenticationToken>();
		var tenantContext = A.Fake<ITenantContext>();
		A.CallTo(() => authToken.UserId).Returns("user-1");
		A.CallTo(() => tenantContext.TenantId).Returns("tenant-1");
		A.CallTo(() => authToken.FirstName).Returns("Jane");

		var token = new AccessToken(authToken, tenantContext);

		// Act & Assert
		token.FirstName.ShouldBe("Jane");
	}

	[Fact]
	public void DelegateLastName_ToAuthenticationToken()
	{
		// Arrange
		var authToken = A.Fake<IAuthenticationToken>();
		var tenantContext = A.Fake<ITenantContext>();
		A.CallTo(() => authToken.UserId).Returns("user-1");
		A.CallTo(() => tenantContext.TenantId).Returns("tenant-1");
		A.CallTo(() => authToken.LastName).Returns("Doe");

		var token = new AccessToken(authToken, tenantContext);

		// Act & Assert
		token.LastName.ShouldBe("Doe");
	}

	[Fact]
	public void DelegateFullName_ToAuthenticationToken()
	{
		// Arrange
		var authToken = A.Fake<IAuthenticationToken>();
		var tenantContext = A.Fake<ITenantContext>();
		A.CallTo(() => authToken.UserId).Returns("user-1");
		A.CallTo(() => tenantContext.TenantId).Returns("tenant-1");
		A.CallTo(() => authToken.FullName).Returns("Jane Doe");

		var token = new AccessToken(authToken, tenantContext);

		// Act & Assert
		token.FullName.ShouldBe("Jane Doe");
	}

	[Fact]
	public void DelegateLogin_ToAuthenticationToken()
	{
		// Arrange
		var authToken = A.Fake<IAuthenticationToken>();
		var tenantContext = A.Fake<ITenantContext>();
		A.CallTo(() => authToken.UserId).Returns("user-1");
		A.CallTo(() => tenantContext.TenantId).Returns("tenant-1");
		A.CallTo(() => authToken.Login).Returns("jdoe");

		var token = new AccessToken(authToken, tenantContext);

		// Act & Assert
		token.Login.ShouldBe("jdoe");
	}

	[Fact]
	public void IAccessTokenUserId_ReturnsEmptyForNullUserId()
	{
		// Arrange
		var authToken = A.Fake<IAuthenticationToken>();
		var tenantContext = A.Fake<ITenantContext>();
		A.CallTo(() => authToken.UserId).Returns(null);
		A.CallTo(() => tenantContext.TenantId).Returns("tenant-1");

		var token = new AccessToken(authToken, tenantContext);

		// Act — explicit IAccessToken.UserId returns empty instead of null
		((IAccessToken)token).UserId.ShouldBe(string.Empty);
	}

	[Fact]
	public void IAuthenticationTokenUserId_ReturnsNullForNullUserId()
	{
		// Arrange
		var authToken = A.Fake<IAuthenticationToken>();
		var tenantContext = A.Fake<ITenantContext>();
		A.CallTo(() => authToken.UserId).Returns(null);
		A.CallTo(() => tenantContext.TenantId).Returns("tenant-1");

		var token = new AccessToken(authToken, tenantContext);

		// Act — IAuthenticationToken.UserId returns null
		((IAuthenticationToken)token).UserId.ShouldBeNull();
	}

	[Fact]
	public void DelegateAuthenticationState_ToAuthenticationToken()
	{
		// Arrange
		var authToken = A.Fake<IAuthenticationToken>();
		var tenantContext = A.Fake<ITenantContext>();
		A.CallTo(() => authToken.UserId).Returns("user-1");
		A.CallTo(() => tenantContext.TenantId).Returns("tenant-1");
		A.CallTo(() => authToken.AuthenticationState).Returns(AuthenticationState.Authenticated);

		var token = new AccessToken(authToken, tenantContext);

		// Act & Assert
		token.AuthenticationState.ShouldBe(AuthenticationState.Authenticated);
		token.IsAuthenticated().ShouldBeTrue();
		token.IsAnonymous().ShouldBeFalse();
	}

	[Fact]
	public void DelegateAnonymousState_ToAuthenticationToken()
	{
		// Arrange
		var authToken = A.Fake<IAuthenticationToken>();
		var tenantContext = A.Fake<ITenantContext>();
		A.CallTo(() => authToken.UserId).Returns("user-1");
		A.CallTo(() => tenantContext.TenantId).Returns("tenant-1");
		A.CallTo(() => authToken.AuthenticationState).Returns(AuthenticationState.Anonymous);

		var token = new AccessToken(authToken, tenantContext);

		// Act & Assert
		token.IsAuthenticated().ShouldBeFalse();
		token.IsAnonymous().ShouldBeTrue();
	}
}
