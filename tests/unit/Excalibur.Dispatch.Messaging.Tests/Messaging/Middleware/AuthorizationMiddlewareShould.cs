// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Security.Claims;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Telemetry;
using Excalibur.Dispatch.Middleware;
using Excalibur.Dispatch.Middleware.Auth;
using Excalibur.Dispatch.Options.Middleware;

using FakeItEasy;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using MsOptions = Microsoft.Extensions.Options.Options;
using MiddlewareAuthResult = global::Excalibur.Dispatch.Middleware.Auth.AuthorizationResult;

namespace Excalibur.Dispatch.Tests.Messaging.Middleware;

/// <summary>
/// Unit tests for the <see cref="AuthorizationMiddleware"/> class.
/// </summary>
/// <remarks>
/// Sprint 414 - Task T414.6: AuthorizationMiddleware tests (0% -> 50%+).
/// Tests authorization middleware implementation including role-based and policy-based authorization.
/// </remarks>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Middleware)]
public sealed class AuthorizationMiddlewareShould
{
	private readonly ILogger<AuthorizationMiddleware> _logger;
	private readonly IAuthorizationService _authorizationService;
	private readonly IMessageContext _context;
	private readonly Dictionary<string, object> _items;
	private readonly DispatchRequestDelegate _successDelegate;

	public AuthorizationMiddlewareShould()
	{
		_logger = A.Fake<ILogger<AuthorizationMiddleware>>();
		_authorizationService = A.Fake<IAuthorizationService>();
		_context = A.Fake<IMessageContext>();
		_items = new Dictionary<string, object>(StringComparer.Ordinal);

		_ = A.CallTo(() => _context.MessageId).Returns("test-message-id");
		_ = A.CallTo(() => _context.Items).Returns(_items);
		_ = A.CallTo(() => _context.Features).Returns(new Dictionary<Type, object>());

		// Configure logger to return a disposable scope (required by middleware)
		_ = A.CallTo(() => _logger.BeginScope(A<Dictionary<string, object>>._))
			.Returns(A.Fake<IDisposable>());
		_ = A.CallTo(() => _logger.BeginScope(A<object>._))
			.Returns(A.Fake<IDisposable>());

		// GetItem<T> is now an extension method that reads from context.Items.
		// No FakeItEasy setup needed -- tests populate _items directly.

		_successDelegate = (msg, ctx, ct) => new ValueTask<IMessageResult>(MessageResult.Success());
	}

	#region Constructor Tests

	[Fact]
	public void ThrowArgumentNullException_WhenOptionsIsNull()
	{
		// Act & Assert
		_ = Should.Throw<ArgumentNullException>(() =>
			new AuthorizationMiddleware(null!, _authorizationService, NullTelemetrySanitizer.Instance, _logger));
	}

	[Fact]
	public void ThrowArgumentNullException_WhenAuthorizationServiceIsNull()
	{
		// Arrange
		var options = MsOptions.Create(new AuthorizationOptions());

		// Act & Assert
		_ = Should.Throw<ArgumentNullException>(() =>
			new AuthorizationMiddleware(options, null!, NullTelemetrySanitizer.Instance, _logger));
	}

	[Fact]
	public void ThrowArgumentNullException_WhenLoggerIsNull()
	{
		// Arrange
		var options = MsOptions.Create(new AuthorizationOptions());

		// Act & Assert
		_ = Should.Throw<ArgumentNullException>(() =>
			new AuthorizationMiddleware(options, _authorizationService, NullTelemetrySanitizer.Instance, null!));
	}

	#endregion

	#region Stage Tests

	[Fact]
	public void HaveAuthorizationStage()
	{
		// Arrange
		var options = MsOptions.Create(new AuthorizationOptions());
		var middleware = new AuthorizationMiddleware(options, _authorizationService, NullTelemetrySanitizer.Instance, _logger);

		// Assert
		middleware.Stage.ShouldBe(DispatchMiddlewareStage.Authorization);
	}

	[Fact]
	public void ApplyToActionsAndEvents()
	{
		// Arrange
		var options = MsOptions.Create(new AuthorizationOptions());
		var middleware = new AuthorizationMiddleware(options, _authorizationService, NullTelemetrySanitizer.Instance, _logger);

		// Assert
		middleware.ApplicableMessageKinds.ShouldBe(MessageKinds.Action | MessageKinds.Event);
	}

	#endregion

	#region InvokeAsync Parameter Validation Tests

	[Fact]
	public async Task ThrowArgumentNullException_WhenMessageIsNull()
	{
		// Arrange
		var options = MsOptions.Create(new AuthorizationOptions());
		var middleware = new AuthorizationMiddleware(options, _authorizationService, NullTelemetrySanitizer.Instance, _logger);

		// Act & Assert
		_ = await Should.ThrowAsync<ArgumentNullException>(
			middleware.InvokeAsync(null!, _context, _successDelegate, CancellationToken.None).AsTask());
	}

	[Fact]
	public async Task ThrowArgumentNullException_WhenContextIsNull()
	{
		// Arrange
		var options = MsOptions.Create(new AuthorizationOptions());
		var middleware = new AuthorizationMiddleware(options, _authorizationService, NullTelemetrySanitizer.Instance, _logger);
		var message = A.Fake<IDispatchMessage>();

		// Act & Assert
		_ = await Should.ThrowAsync<ArgumentNullException>(
			middleware.InvokeAsync(message, null!, _successDelegate, CancellationToken.None).AsTask());
	}

	[Fact]
	public async Task ThrowArgumentNullException_WhenNextDelegateIsNull()
	{
		// Arrange
		var options = MsOptions.Create(new AuthorizationOptions());
		var middleware = new AuthorizationMiddleware(options, _authorizationService, NullTelemetrySanitizer.Instance, _logger);
		var message = A.Fake<IDispatchMessage>();

		// Act & Assert
		_ = await Should.ThrowAsync<ArgumentNullException>(
			middleware.InvokeAsync(message, _context, null!, CancellationToken.None).AsTask());
	}

	#endregion

	#region Disabled Authorization Tests

	[Fact]
	public async Task PassThroughDirectly_WhenDisabled()
	{
		// Arrange
		var options = MsOptions.Create(new AuthorizationOptions { Enabled = false });
		var middleware = new AuthorizationMiddleware(options, _authorizationService, NullTelemetrySanitizer.Instance, _logger);
		var message = A.Fake<IDispatchMessage>();

		// Act
		var result = await middleware.InvokeAsync(message, _context, _successDelegate, CancellationToken.None);

		// Assert
		result.Succeeded.ShouldBeTrue();
		A.CallTo(() => _authorizationService.AuthorizeAsync(
			A<IDispatchMessage>._,
			A<IMessageContext>._,
			A<ClaimsPrincipal>._,
			A<CancellationToken>._)).MustNotHaveHappened();
	}

	#endregion

	#region Authorization Service Tests

	[Fact]
	public async Task CallAuthorizationService_WhenEnabled()
	{
		// Arrange
		var options = MsOptions.Create(new AuthorizationOptions
		{
			Enabled = true,
			AllowAnonymousAccess = false
		});
		var middleware = new AuthorizationMiddleware(options, _authorizationService, NullTelemetrySanitizer.Instance, _logger);
		var message = A.Fake<IDispatchMessage>();

		// Setup a subject to avoid anonymous check
		_items["Principal"] = Authenticated(new Claim(ClaimTypes.NameIdentifier, "user-123"));

		_ = A.CallTo(() => _authorizationService.AuthorizeAsync(
			A<IDispatchMessage>._,
			A<IMessageContext>._,
			A<ClaimsPrincipal>._,
			A<CancellationToken>._))
			.Returns(MiddlewareAuthResult.Success());

		// Act
		var result = await middleware.InvokeAsync(message, _context, _successDelegate, CancellationToken.None);

		// Assert
		result.Succeeded.ShouldBeTrue();
		_ = A.CallTo(() => _authorizationService.AuthorizeAsync(
			A<IDispatchMessage>._,
			A<IMessageContext>._,
			A<ClaimsPrincipal>._,
			A<CancellationToken>._)).MustHaveHappenedOnceExactly();
	}

	[Fact]
	public async Task ThrowUnauthorizedAccessException_WhenAuthorizationFails()
	{
		// Arrange
		var options = MsOptions.Create(new AuthorizationOptions
		{
			Enabled = true,
			AllowAnonymousAccess = false
		});
		var middleware = new AuthorizationMiddleware(options, _authorizationService, NullTelemetrySanitizer.Instance, _logger);
		var message = A.Fake<IDispatchMessage>();

		_items["Principal"] = Authenticated(new Claim(ClaimTypes.NameIdentifier, "user-123"));

		_ = A.CallTo(() => _authorizationService.AuthorizeAsync(
			A<IDispatchMessage>._,
			A<IMessageContext>._,
			A<ClaimsPrincipal>._,
			A<CancellationToken>._))
			.Returns(MiddlewareAuthResult.Failure("Access denied"));

		// Act & Assert
		_ = await Should.ThrowAsync<UnauthorizedAccessException>(
			middleware.InvokeAsync(message, _context, _successDelegate, CancellationToken.None).AsTask());
	}

	#endregion

	#region Anonymous Access Tests

	[Fact]
	public async Task AllowAnonymousAccess_WhenConfiguredAndNoSubject()
	{
		// Arrange
		var options = MsOptions.Create(new AuthorizationOptions
		{
			Enabled = true,
			AllowAnonymousAccess = true
		});
		var middleware = new AuthorizationMiddleware(options, _authorizationService, NullTelemetrySanitizer.Instance, _logger);
		// Use concrete message type instead of fake - fakes can have unexpected behavior with GetType()
		var message = new TestActionMessage();

		// No user/subject set - Items dictionary is empty, GetItem extension returns null by default

		// Act
		var result = await middleware.InvokeAsync(message, _context, _successDelegate, CancellationToken.None);

		// Assert
		result.Succeeded.ShouldBeTrue();
		// Authorization service should not be called when anonymous access is allowed and no subject
		A.CallTo(() => _authorizationService.AuthorizeAsync(
			A<IDispatchMessage>._,
			A<IMessageContext>._,
			A<ClaimsPrincipal>._,
			A<CancellationToken>._)).MustNotHaveHappened();
	}

	[Fact]
	public async Task ThrowUnauthorizedAccessException_WhenNoSubjectAndAnonymousNotAllowed()
	{
		// Arrange
		var options = MsOptions.Create(new AuthorizationOptions
		{
			Enabled = true,
			AllowAnonymousAccess = false
		});
		var middleware = new AuthorizationMiddleware(options, _authorizationService, NullTelemetrySanitizer.Instance, _logger);
		// Use concrete message type instead of fake
		var message = new TestActionMessage();

		// No user/subject set - Items dictionary is empty

		// Act & Assert
		_ = await Should.ThrowAsync<UnauthorizedAccessException>(
			middleware.InvokeAsync(message, _context, _successDelegate, CancellationToken.None).AsTask());
	}

	#endregion

	#region Bypass Authorization Tests

	[Fact]
	public async Task BypassAuthorization_WhenMessageTypeIsInBypassList()
	{
		// Arrange
		var message = new TestActionMessage();
		var options = MsOptions.Create(new AuthorizationOptions
		{
			Enabled = true,
			BypassAuthorizationForTypes = [nameof(TestActionMessage)]
		});
		var middleware = new AuthorizationMiddleware(options, _authorizationService, NullTelemetrySanitizer.Instance, _logger);

		// No user/subject set but should still pass due to bypass

		// Act
		var result = await middleware.InvokeAsync(message, _context, _successDelegate, CancellationToken.None);

		// Assert
		result.Succeeded.ShouldBeTrue();
		A.CallTo(() => _authorizationService.AuthorizeAsync(
			A<IDispatchMessage>._,
			A<IMessageContext>._,
			A<ClaimsPrincipal>._,
			A<CancellationToken>._)).MustNotHaveHappened();
	}

	[Fact]
	public async Task BypassAuthorization_WhenMessageHasAllowAnonymousAttribute()
	{
		// Arrange
		var options = MsOptions.Create(new AuthorizationOptions
		{
			Enabled = true,
			AllowAnonymousAccess = false
		});
		var middleware = new AuthorizationMiddleware(options, _authorizationService, NullTelemetrySanitizer.Instance, _logger);
		var message = new AllowAnonymousTestMessage();

		// No user/subject set but should still pass due to attribute

		// Act
		var result = await middleware.InvokeAsync(message, _context, _successDelegate, CancellationToken.None);

		// Assert
		result.Succeeded.ShouldBeTrue();
		A.CallTo(() => _authorizationService.AuthorizeAsync(
			A<IDispatchMessage>._,
			A<IMessageContext>._,
			A<ClaimsPrincipal>._,
			A<CancellationToken>._)).MustNotHaveHappened();
	}

	[Fact]
	public async Task SkipClaimsLookup_WhenMessageBypassesAuthorization()
	{
		// Arrange
		var options = MsOptions.Create(new AuthorizationOptions
		{
			Enabled = true,
			BypassAuthorizationForTypes = [nameof(TestActionMessage)],
		});
		var middleware = new AuthorizationMiddleware(options, _authorizationService, NullTelemetrySanitizer.Instance, _logger);
		var message = new TestActionMessage();

		// Act
		var result = await middleware.InvokeAsync(message, _context, _successDelegate, CancellationToken.None);

		// Assert
		result.Succeeded.ShouldBeTrue();
		// GetItem is now an extension method reading from Items dictionary -- cannot intercept with FakeItEasy.
		// The bypass behavior is verified by confirming the auth service was never called
		// and the result is successful despite no subject being present.
		_items.ShouldBeEmpty("No items should have been added by the middleware during bypass");
		A.CallTo(() => _authorizationService.AuthorizeAsync(
			A<IDispatchMessage>._,
			A<IMessageContext>._,
			A<ClaimsPrincipal>._,
			A<CancellationToken>._)).MustNotHaveHappened();
	}

	#endregion

	#region Context Extraction Tests

	[Fact]
	public async Task ExtractSubjectFromPrincipalNameIdentifier()
	{
		// Arrange
		var options = MsOptions.Create(new AuthorizationOptions
		{
			Enabled = true
		});
		var middleware = new AuthorizationMiddleware(options, _authorizationService, NullTelemetrySanitizer.Instance, _logger);
		var message = A.Fake<IDispatchMessage>();

		_items["Principal"] = Authenticated(new Claim(ClaimTypes.NameIdentifier, "user-from-userid"));

		_ = A.CallTo(() => _authorizationService.AuthorizeAsync(
			A<IDispatchMessage>._,
			A<IMessageContext>._,
			A<ClaimsPrincipal>._,
			A<CancellationToken>._))
			.Returns(MiddlewareAuthResult.Success());

		// Act
		_ = await middleware.InvokeAsync(message, _context, _successDelegate, CancellationToken.None);

		// Assert - Authorization service was called (subject was extracted)
		_ = A.CallTo(() => _authorizationService.AuthorizeAsync(
			A<IDispatchMessage>._,
			A<IMessageContext>._,
			A<ClaimsPrincipal>._,
			A<CancellationToken>._)).MustHaveHappenedOnceExactly();
	}

	[Fact]
	public async Task ExtractSubjectFromPrincipalSubClaim_WhenNameIdentifierNotPresent()
	{
		// Arrange
		var options = MsOptions.Create(new AuthorizationOptions
		{
			Enabled = true
		});
		var middleware = new AuthorizationMiddleware(options, _authorizationService, NullTelemetrySanitizer.Instance, _logger);
		var message = A.Fake<IDispatchMessage>();

		// No NameIdentifier claim: the subject comes from the "sub" claim of the authenticated principal
		_items["Principal"] = Authenticated(new Claim("sub", "subject-id-value"));

		_ = A.CallTo(() => _authorizationService.AuthorizeAsync(
			A<IDispatchMessage>._,
			A<IMessageContext>._,
			A<ClaimsPrincipal>._,
			A<CancellationToken>._))
			.Returns(MiddlewareAuthResult.Success());

		// Act
		_ = await middleware.InvokeAsync(message, _context, _successDelegate, CancellationToken.None);

		// Assert - Authorization service was called (subject was extracted)
		_ = A.CallTo(() => _authorizationService.AuthorizeAsync(
			A<IDispatchMessage>._,
			A<IMessageContext>._,
			A<ClaimsPrincipal>._,
			A<CancellationToken>._)).MustHaveHappenedOnceExactly();
	}

	[Fact]
	public async Task ExtractSubjectFromPrincipalName_WhenOthersNotPresent()
	{
		// Arrange
		var options = MsOptions.Create(new AuthorizationOptions
		{
			Enabled = true
		});
		var middleware = new AuthorizationMiddleware(options, _authorizationService, NullTelemetrySanitizer.Instance, _logger);
		var message = A.Fake<IDispatchMessage>();

		// Neither claim present: the subject is the authenticated identity name
		_items["Principal"] = Authenticated(new Claim(ClaimTypes.Name, "service-id-value"));

		_ = A.CallTo(() => _authorizationService.AuthorizeAsync(
			A<IDispatchMessage>._,
			A<IMessageContext>._,
			A<ClaimsPrincipal>._,
			A<CancellationToken>._))
			.Returns(MiddlewareAuthResult.Success());

		// Act
		_ = await middleware.InvokeAsync(message, _context, _successDelegate, CancellationToken.None);

		// Assert - Authorization service was called (subject was extracted)
		_ = A.CallTo(() => _authorizationService.AuthorizeAsync(
			A<IDispatchMessage>._,
			A<IMessageContext>._,
			A<ClaimsPrincipal>._,
			A<CancellationToken>._)).MustHaveHappenedOnceExactly();
	}

	#endregion

	#region Exception Handling Tests

	[Fact]
	public async Task RethrowNonUnauthorizedAccessExceptions()
	{
		// Arrange
		var options = MsOptions.Create(new AuthorizationOptions
		{
			Enabled = true
		});
		var middleware = new AuthorizationMiddleware(options, _authorizationService, NullTelemetrySanitizer.Instance, _logger);
		var message = A.Fake<IDispatchMessage>();

		_items["Principal"] = Authenticated(new Claim(ClaimTypes.NameIdentifier, "user-123"));

		_ = A.CallTo(() => _authorizationService.AuthorizeAsync(
			A<IDispatchMessage>._,
			A<IMessageContext>._,
			A<ClaimsPrincipal>._,
			A<CancellationToken>._))
			.Throws(new InvalidOperationException("Service error"));

		// Act & Assert
		_ = await Should.ThrowAsync<InvalidOperationException>(
			middleware.InvokeAsync(message, _context, _successDelegate, CancellationToken.None).AsTask());
	}

	#endregion

	#region Test Fixtures

	private static ClaimsPrincipal Authenticated(Claim claim) =>
		new(new ClaimsIdentity([claim], authenticationType: "Test"));

	/// <summary>
	/// Test action message for authorization tests.
	/// </summary>
	private sealed class TestActionMessage : IDispatchMessage;

	/// <summary>
	/// Test message with AllowAnonymous attribute.
	/// </summary>
	[AllowAnonymous]
	private sealed class AllowAnonymousTestMessage : IDispatchMessage;

	#endregion
}
