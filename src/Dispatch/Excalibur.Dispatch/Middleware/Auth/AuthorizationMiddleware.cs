// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Diagnostics;
using System.Globalization;
using System.Security.Claims;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Diagnostics;
using Excalibur.Dispatch.Features;
using Excalibur.Dispatch.Options.Middleware;
using Excalibur.Dispatch.Telemetry;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Excalibur.Dispatch.Middleware.Auth;

/// <summary>
/// Middleware responsible for authorizing message processing based on user roles, claims, grants, or other authorization policies.
/// </summary>
/// <remarks>
/// This middleware operates after authentication and tenant resolution to enforce authorization policies. It:
/// <list type="bullet">
/// <item> Reads identity only from the authenticated principal an authentication step stored in the context, never from inbound metadata </item>
/// <item> Evaluates authorization policies against message types </item>
/// <item> Supports role-based, claim-based, and resource-based authorization </item>
/// <item> Integrates with external authorization systems (OPA, etc.) </item>
/// <item> Provides extensibility for custom authorization logic </item>
/// </list>
/// </remarks>
[AppliesTo(MessageKinds.Action | MessageKinds.Event)]
public sealed partial class AuthorizationMiddleware : IDispatchMiddleware
{
	private const string PrincipalItemKey = "Principal";
	private const int MaxCacheEntries = 1024;
	private static readonly ConcurrentDictionary<Type, bool> AllowAnonymousAttributeCache = new();
	private static readonly Func<ILogger, string, string, string, IDisposable?> AuthorizationLogScope =
		LoggerMessage.DefineScope<string, string, string>(
			"SubjectId:{SubjectId} TenantId:{TenantId} Roles:{Roles}");

	private static readonly ActivitySource ActivitySource = new(DispatchTelemetryConstants.ActivitySources.AuthorizationMiddleware, "1.0.0");

	private readonly AuthorizationOptions _options;
	private readonly IAuthorizationService _authorizationService;
	private readonly ITelemetrySanitizer _sanitizer;
	private readonly ILogger<AuthorizationMiddleware> _logger;
	private readonly FrozenSet<string>? _bypassAuthorizationTypes;

	/// <summary>
	/// Initializes a new instance of the <see cref="AuthorizationMiddleware"/> class.
	/// Creates a new authorization middleware instance.
	/// </summary>
	/// <param name="options"> Configuration options for authorization. </param>
	/// <param name="authorizationService"> Service for evaluating authorization policies. </param>
	/// <param name="sanitizer"> The telemetry sanitizer for PII protection. </param>
	/// <param name="logger"> Logger for diagnostic information. </param>
	public AuthorizationMiddleware(
		IOptions<AuthorizationOptions> options,
		IAuthorizationService authorizationService,
		ITelemetrySanitizer sanitizer,
		ILogger<AuthorizationMiddleware> logger)
	{
		ArgumentNullException.ThrowIfNull(options);
		ArgumentNullException.ThrowIfNull(authorizationService);
		ArgumentNullException.ThrowIfNull(sanitizer);
		ArgumentNullException.ThrowIfNull(logger);

		_options = options.Value;
		_authorizationService = authorizationService;
		_sanitizer = sanitizer;
		_logger = logger;
		_bypassAuthorizationTypes = _options.BypassAuthorizationForTypes is { Length: > 0 } bypassTypes
			? bypassTypes.ToFrozenSet(StringComparer.Ordinal)
			: null;
	}

	/// <inheritdoc />
	public DispatchMiddlewareStage? Stage => DispatchMiddlewareStage.Authorization;

	/// <inheritdoc />
	/// <remarks>
	/// Authorization applies to both Actions (commands/queries) and Events. Events are not necessarily internal: an event arriving from a
	/// transport adapter is inbound and untrusted, and an event handler that mutates state is reachable on that path, so it is authorized on
	/// the same terms as an Action. Documents are excluded.
	/// <para>
	/// This value must stay in agreement with the <c>AppliesTo</c> attribute on this type. The attribute and this property are read by
	/// different consumers of the applicability decision, so changing one alone makes those consumers disagree about whether authorization
	/// applies to the same message.
	/// </para>
	/// </remarks>
	public MessageKinds ApplicableMessageKinds => MessageKinds.Action | MessageKinds.Event;

	/// <inheritdoc />
	public async ValueTask<IMessageResult> InvokeAsync(
		IDispatchMessage message,
		IMessageContext context,
		DispatchRequestDelegate nextDelegate,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(message);
		ArgumentNullException.ThrowIfNull(context);
		ArgumentNullException.ThrowIfNull(nextDelegate);

		using var activity = ActivitySource.StartActivity("AuthorizationMiddleware.Invoke");

		// Skip authorization if disabled
		if (!_options.Enabled)
		{
			return await nextDelegate(message, context, cancellationToken).ConfigureAwait(false);
		}

		var messageRuntimeType = message.GetType();
		var messageType = messageRuntimeType.Name;

		// Fast path: when message type bypasses authorization, avoid identity extraction and scope setup.
		if (!RequiresAuthorization(messageRuntimeType, messageType))
		{
			LogMessageDoesNotRequireAuthorization(messageType);
			return await nextDelegate(message, context, cancellationToken).ConfigureAwait(false);
		}

		// Extract authorization context
		var authIdentityContext = ExtractAuthorizationIdentityContext(context, messageRuntimeType);

		// Set up logging scope with authorization context
		using var logScope = CreateAuthorizationLoggingScope(authIdentityContext);

		// Set up OpenTelemetry activity tags
		SetAuthorizationActivityTags(authIdentityContext);

		LogEvaluatingAuthorizationForMessage(messageType, authIdentityContext.SubjectId ?? "anonymous");

		try
		{
			// Evaluate authorization policy
			var authResult = await EvaluateAuthorizationAsync(
					message,
					context,
					messageType,
					authIdentityContext,
					cancellationToken)
				.ConfigureAwait(false);

			if (!authResult.IsAuthorized)
			{
				var reason = string.IsNullOrWhiteSpace(authResult.Reason)
					? Resources.AuthorizationMiddleware_NoReasonProvided
					: authResult.Reason;
				var accessDeniedMessage = string.Format(
					CultureInfo.CurrentCulture,
					ErrorMessages.AccessDeniedForMessageType,
					messageType,
					reason);
				var exception = new UnauthorizedAccessException(accessDeniedMessage);

				LogAuthorizationFailedForMessage(messageType, authIdentityContext.SubjectId ?? "anonymous",
					reason, exception);

				throw exception;
			}

			LogAuthorizationSucceededForMessage(messageType, authIdentityContext.SubjectId ?? "anonymous");

			// Continue pipeline execution
			var result = await nextDelegate(message, context, cancellationToken).ConfigureAwait(false);

			return result;
		}
		catch (Exception ex) when (ex is not UnauthorizedAccessException)
		{
			LogExceptionDuringAuthorizationEvaluation(messageType, ex);
			throw;
		}
	}

	/// <summary>
	/// Builds the identity used for authorization from the principal an authentication step established.
	/// </summary>
	/// <remarks>
	/// Identity comes only from an authenticated <see cref="ClaimsPrincipal"/> stored under the <c>Principal</c> context
	/// item, which is an object an authentication middleware places in-process. String items such as <c>UserId</c>,
	/// <c>Roles</c> or <c>claim:*</c> are never read: inbound metadata is copied into the context as strings, so reading
	/// them would let a publisher choose the identity it is authorized as.
	/// </remarks>
	private static AuthorizationIdentityContext ExtractAuthorizationIdentityContext(
		IMessageContext context,
		Type messageType)
	{
		var principal = context.GetItem<ClaimsPrincipal>(PrincipalItemKey);

		// A caller stated by the entry point that received this invocation is the identity to authorize.
		// It is read here and never written: an authentication step that produced a principal for the same
		// invocation must name the same subject, and a disagreement is refused rather than resolved, because
		// either choice would authorize one party's request on another party's rights.
		if (context.GetCallerFeature() is { } caller)
		{
			if (principal?.Identity?.IsAuthenticated == true
				&& !NamesSameSubject(principal, caller.Principal))
			{
				throw new UnauthorizedAccessException(
					"The authenticated principal for this message does not name the same subject as the caller its entry point stated.");
			}

			principal = caller.Principal;
		}

		if (principal?.Identity?.IsAuthenticated != true)
		{
			return new AuthorizationIdentityContext(null, null, context.GetTenantId(), [], messageType);
		}

		var subjectId = principal.FindFirst(ClaimTypes.NameIdentifier)?.Value
						?? principal.FindFirst("sub")?.Value
						?? principal.Identity.Name;

		var roles = principal.FindAll(ClaimTypes.Role).Select(static c => c.Value).ToArray();

		return new AuthorizationIdentityContext(principal, subjectId, context.GetTenantId(), roles, messageType);
	}

	/// <summary>
	/// Two principals agree only when both name a subject and the names are ordinally equal. A principal that
	/// names no subject agrees with nothing.
	/// </summary>
	private static bool NamesSameSubject(ClaimsPrincipal first, ClaimsPrincipal second)
	{
		var firstSubject = SubjectOf(first);
		var secondSubject = SubjectOf(second);
		return !string.IsNullOrEmpty(firstSubject)
			&& !string.IsNullOrEmpty(secondSubject)
			&& string.Equals(firstSubject, secondSubject, StringComparison.Ordinal);
	}

	private static string? SubjectOf(ClaimsPrincipal principal) =>
		principal.FindFirst(ClaimTypes.NameIdentifier)?.Value
		?? principal.FindFirst("sub")?.Value
		?? principal.Identity?.Name;

	/// <summary>
	/// Sets OpenTelemetry activity tags for authorization tracing.
	/// </summary>
	private void SetAuthorizationActivityTags(AuthorizationIdentityContext authContext)
	{
		var activity = Activity.Current;
		if (activity == null)
		{
			return;
		}

		if (!string.IsNullOrEmpty(authContext.SubjectId))
		{
			SetSanitizedTag(activity, "auth.subject_id", authContext.SubjectId);
		}

		if (!string.IsNullOrEmpty(authContext.TenantId))
		{
			SetSanitizedTag(activity, "auth.tenant_id", authContext.TenantId);
		}

		if (authContext.Roles.Length > 0)
		{
			_ = activity.SetTag("auth.roles", string.Join(',', authContext.Roles));
		}
	}

	private void SetSanitizedTag(Activity activity, string tagName, string? rawValue)
	{
		var sanitized = _sanitizer.SanitizeTag(tagName, rawValue);
		if (sanitized is not null)
		{
			_ = activity.SetTag(tagName, sanitized);
		}
	}

	// Source-generated logging methods
	[LoggerMessage(MiddlewareEventId.AuthorizationMiddlewareExecuting, LogLevel.Debug,
		"Message type {MessageType} does not require authorization")]
	private partial void LogMessageDoesNotRequireAuthorization(string messageType);

	[LoggerMessage(MiddlewareEventId.AuthorizationGranted + 4, LogLevel.Debug,
		"Anonymous access allowed for message {MessageType}")]
	private partial void LogAnonymousAccessAllowed(string messageType);

	[LoggerMessage(MiddlewareEventId.PolicyEvaluationStarted, LogLevel.Debug,
		"Evaluating authorization for message {MessageType}, subject {SubjectId}")]
	private partial void LogEvaluatingAuthorizationForMessage(string messageType, string subjectId);

	[LoggerMessage(MiddlewareEventId.AuthorizationDenied, LogLevel.Warning,
		"Authorization failed for message {MessageType}, subject {SubjectId}: {Reason}")]
	private partial void LogAuthorizationFailedForMessage(string messageType, string subjectId, string reason, Exception? ex);

	[LoggerMessage(MiddlewareEventId.AuthorizationGranted, LogLevel.Debug,
		"Authorization succeeded for message {MessageType}, subject {SubjectId}")]
	private partial void LogAuthorizationSucceededForMessage(string messageType, string subjectId);

	[LoggerMessage(MiddlewareEventId.PolicyEvaluationCompleted, LogLevel.Error,
		"Exception during authorization evaluation for {MessageType}")]
	private partial void LogExceptionDuringAuthorizationEvaluation(string messageType, Exception ex);

	/// <summary>
	/// Evaluates authorization policy for the message.
	/// </summary>
	private async Task<AuthorizationResult> EvaluateAuthorizationAsync(
		IDispatchMessage message,
		IMessageContext context,
		string messageTypeName,
		AuthorizationIdentityContext authIdentityContext,
		CancellationToken cancellationToken)
	{
		// Allow anonymous access if configured and no authenticated principal is present
		if (authIdentityContext.Principal is null)
		{
			if (_options.AllowAnonymousAccess)
			{
				LogAnonymousAccessAllowed(messageTypeName);
				return AuthorizationResult.Success();
			}

			return AuthorizationResult.Failure(ErrorMessages.NoAuthenticatedSubjectFound);
		}

		// Delegate to authorization service for policy evaluation
		return await _authorizationService.AuthorizeAsync(message, context, authIdentityContext.Principal, cancellationToken)
			.ConfigureAwait(false);
	}

	/// <summary>
	/// Answers, from the message type and the options alone, whether this middleware refuses a caller that is
	/// not authenticated. An entry point uses it to refuse such a call before it reads the message's content.
	/// It is the same decision this middleware makes on the path, from the same inputs, so the early answer
	/// can only be a refusal the path would also make.
	/// </summary>
	internal static bool DeniesUnauthenticatedCaller(Type messageType, AuthorizationOptions options) =>
		options.Enabled
		&& !options.AllowAnonymousAccess
		&& !HasAllowAnonymousAttribute(messageType)
		&& (options.BypassAuthorizationForTypes is not { Length: > 0 } bypassed
			|| Array.IndexOf(bypassed, messageType.Name) < 0);

	private static bool HasAllowAnonymousAttribute(Type messageType)
	{
		if (!AllowAnonymousAttributeCache.TryGetValue(messageType, out var hasAllowAnonymousAttribute))
		{
			hasAllowAnonymousAttribute = messageType.GetCustomAttributes(typeof(AllowAnonymousAttribute), inherit: true).Length != 0;
			if (AllowAnonymousAttributeCache.Count < MaxCacheEntries)
			{
				_ = AllowAnonymousAttributeCache.TryAdd(messageType, hasAllowAnonymousAttribute);
			}
		}

		return hasAllowAnonymousAttribute;
	}

	/// <summary>
	/// Determines if a message type requires authorization.
	/// </summary>
	private bool RequiresAuthorization(Type messageType, string messageTypeName)
	{
		// Check for explicit bypass attributes
		if (HasAllowAnonymousAttribute(messageType))
		{
			return false;
		}

		// Check if message type is in the bypass list
		if (_bypassAuthorizationTypes?.Contains(messageTypeName) == true)
		{
			return false;
		}

		// Default: require authorization for actions
		return true;
	}

	/// <summary>
	/// Creates a logging scope with authorization context.
	/// </summary>
	/// <exception cref="InvalidOperationException"></exception>
	private IDisposable CreateAuthorizationLoggingScope(AuthorizationIdentityContext authContext)
	{
		return AuthorizationLogScope(
				   _logger,
				   authContext.SubjectId ?? string.Empty,
				   authContext.TenantId ?? string.Empty,
				   authContext.Roles.Length > 0 ? string.Join(',', authContext.Roles) : string.Empty)
			   ?? throw new InvalidOperationException(ErrorMessages.LoggerIsNotInitialized);
	}

	/// <summary>
	/// Internal structure to hold authorization identity context during processing.
	/// </summary>
	private readonly record struct AuthorizationIdentityContext(
		ClaimsPrincipal? Principal,
		string? SubjectId,
		string? TenantId,
		string[] Roles,
		Type MessageType);
}
