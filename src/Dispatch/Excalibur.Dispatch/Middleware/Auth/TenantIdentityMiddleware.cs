// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Claims;
using System.Text.RegularExpressions;

using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Diagnostics;
using Excalibur.Dispatch.Features;
using Excalibur.Dispatch.Options.Middleware;
using Excalibur.Dispatch.Telemetry;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Excalibur.Dispatch.Middleware.Auth;

/// <summary>
/// Middleware responsible for establishing and validating tenant identity context in multi-tenant scenarios where message processing needs
/// to be isolated per tenant.
/// </summary>
/// <remarks>
/// This middleware operates early in the pipeline to ensure tenant context is available to all subsequent middleware and handlers. It:
/// <list type="bullet">
/// <item> Extracts tenant identifiers from the configured header item, from <see cref="ITenantAware"/> on the message, or from the
/// <c>tenant_id</c> / <c>tid</c> claim of an authenticated principal already in the context </item>
/// <item> Refuses an asserted tenant that contradicts the authenticated principal's tenant claim, including a principal that
/// <see cref="AuthenticationMiddleware"/> establishes later in the pipeline, which also replaces a merely defaulted tenant </item>
/// <item> Refuses a tenant identifier carrying leading or trailing whitespace, from any source, with the same
/// <see cref="UnauthorizedAccessException"/> an identifier failing <see cref="TenantIdentityOptions.TenantIdPattern"/>
/// receives; it is never trimmed and never replaced by the default tenant </item>
/// <item> Fails with <see cref="TenantRequiredException"/> when <see cref="TenantContextOptions.RequireTenant"/> is set and no tenant
/// resolves, instead of substituting the default tenant </item>
/// <item> Establishes tenant isolation boundaries </item>
/// <item> Propagates tenant context through the message flow </item>
/// <item> Integrates with structured logging and tracing </item>
/// </list>
/// </remarks>
[AppliesTo(MessageKinds.All)]
public sealed partial class TenantIdentityMiddleware : IDispatchMiddleware, IEstablishesTenantContext
{
	private const int MaxCacheEntries = 1024;
	private static readonly ConcurrentDictionary<string, Lazy<Regex>> TenantIdPatternRegexCache = new(StringComparer.Ordinal);
	private static readonly Func<ILogger, string, string, string, IDisposable?> TenantLogScope =
		LoggerMessage.DefineScope<string, string, string>(
			"TenantId:{TenantId} TenantName:{TenantName} TenantRegion:{TenantRegion}");

	private readonly TenantIdentityOptions _options;
	private readonly bool _tenantRequired;
	private readonly Lazy<Regex>? _tenantIdPatternRegex;
	private readonly ITelemetrySanitizer _sanitizer;
	private readonly ILogger<TenantIdentityMiddleware> _logger;

	/// <summary>
	/// Initializes a new instance of the <see cref="TenantIdentityMiddleware" /> class. Creates a new tenant identity middleware instance.
	/// </summary>
	/// <param name="options"> Configuration options for tenant identity processing. </param>
	/// <param name="tenantContextOptions"> The tenancy mode; when a tenant is required, an unresolved tenant fails instead of defaulting. </param>
	/// <param name="sanitizer"> The telemetry sanitizer for PII protection. </param>
	/// <param name="logger"> Logger for diagnostic information. </param>
	public TenantIdentityMiddleware(
		IOptions<TenantIdentityOptions> options,
		IOptions<TenantContextOptions> tenantContextOptions,
		ITelemetrySanitizer sanitizer,
		ILogger<TenantIdentityMiddleware> logger)
	{
		ArgumentNullException.ThrowIfNull(options);
		ArgumentNullException.ThrowIfNull(tenantContextOptions);
		ArgumentNullException.ThrowIfNull(sanitizer);
		ArgumentNullException.ThrowIfNull(logger);

		_options = options.Value;
		_tenantRequired = tenantContextOptions.Value.RequireTenant;
		_tenantIdPatternRegex = ResolveTenantIdPatternRegex(_options.TenantIdPattern);
		_sanitizer = sanitizer;
		_logger = logger;
	}

	/// <inheritdoc />
	public DispatchMiddlewareStage? Stage => DispatchMiddlewareStage.PreProcessing;

	/// <inheritdoc />
	public MessageKinds ApplicableMessageKinds => MessageKinds.All;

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

		// Skip processing if tenant identity is disabled
		if (!_options.Enabled)
		{
			return await nextDelegate(message, context, cancellationToken).ConfigureAwait(false);
		}

		// Extract and validate tenant context
		var tenantContext =
			await ResolveTenantContextAsync(message, context, cancellationToken)
				.ConfigureAwait(false);

		// Validate tenant access if validation is enabled
		if (_options.ValidateTenantAccess)
		{
			await ValidateTenantAccessAsync(tenantContext, context, cancellationToken).ConfigureAwait(false);
		}

		// Set tenant context for downstream middleware and handlers
		SetTenantContext(context, tenantContext);

		// Establish the AMBIENT tenant for the remainder of the pipeline. The entries written above reach
		// only readers that hold this message context; everything that resolves ITenantContext instead --
		// authorization, and the per-store ambient fallbacks -- reads the ambient holder and saw no tenant
		// at all, so a tenant this middleware had successfully resolved never reached the code that acts
		// on it. The scope is disposed with this frame, restoring whatever was ambient before, so a nested
		// dispatch cannot leak its tenant back to its caller.
		using var tenantScope = TenantContextHolder.BeginScope(tenantContext.TenantId);

		// Set up logging scope with tenant information
		using var logScope = CreateTenantLoggingScope(tenantContext);

		// Set up OpenTelemetry activity tags
		SetTenantActivityTags(tenantContext);

		LogTenantContextEstablished(message.GetType().Name, tenantContext.TenantId);

		try
		{
			// Continue pipeline execution with tenant context
			var result = await nextDelegate(message, context, cancellationToken).ConfigureAwait(false);

			LogTenantContextMaintained(tenantContext.TenantId);

			return result;
		}
		catch (Exception ex)
		{
			LogTenantProcessingException(tenantContext.TenantId, ex);
			throw;
		}
	}

	/// <summary>
	/// Reads the tenant a message declares through <see cref="ITenantAware"/>. No reflection: a message that carries a tenant opts in by
	/// implementing the interface, which survives trimming and Native AOT.
	/// </summary>
	private static string? ExtractTenantFromMessage(IDispatchMessage message) =>
		message is ITenantAware tenantAware ? tenantAware.TenantId : null;

	/// <summary>
	/// Reads the tenant claim of an authenticated principal that an earlier step stored in the context, if there is one.
	/// </summary>
	private static string? ExtractAuthenticatedTenant(IMessageContext context) =>
		TenantClaimBinding.ClaimedTenant(context.GetItem<ClaimsPrincipal>("Principal"));

	/// <summary>
	/// Extracts a header value from the message context.
	/// </summary>
	private static string? ExtractHeaderValue(IMessageContext context, string? headerName)
	{
		if (string.IsNullOrEmpty(headerName))
		{
			return null;
		}

		var value = context.GetItem<object>(headerName);
		return value?.ToString();
	}

	/// <summary>
	/// Sets OpenTelemetry activity tags for tenant tracing.
	/// </summary>
	private void SetTenantActivityTags(TenantContext tenantContext)
	{
		var activity = Activity.Current;
		if (activity == null)
		{
			return;
		}

		SetSanitizedTag(activity, "tenant.id", tenantContext.TenantId);

		if (!string.IsNullOrEmpty(tenantContext.TenantName))
		{
			SetSanitizedTag(activity, "tenant.name", tenantContext.TenantName);
		}

		if (!string.IsNullOrEmpty(tenantContext.TenantRegion))
		{
			_ = activity.SetTag("tenant.region", tenantContext.TenantRegion);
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
	[LoggerMessage(MiddlewareEventId.TenancyMiddlewareExecuting, LogLevel.Debug,
		"Established tenant context for message {MessageType} with tenant ID {TenantId}")]
	private partial void LogTenantContextEstablished(string messageType, string tenantId);

	[LoggerMessage(MiddlewareEventId.TenantContextSet, LogLevel.Debug,
		"Tenant context maintained through pipeline execution for tenant {TenantId}")]
	private partial void LogTenantContextMaintained(string tenantId);

	[LoggerMessage(MiddlewareEventId.TenantContextSet + 10, LogLevel.Error,
		"Exception occurred during message processing for tenant {TenantId}")]
	private partial void LogTenantProcessingException(string tenantId, Exception ex);

	[LoggerMessage(MiddlewareEventId.TenantIdentified, LogLevel.Debug,
		"Using default tenant ID: {TenantId}")]
	private partial void LogUsingDefaultTenant(string tenantId);

	[LoggerMessage(MiddlewareEventId.TenantNotFound, LogLevel.Error,
		"Tenant identification failed for message {MessageType}")]
	private partial void LogTenantIdentificationFailed(string messageType, Exception ex);

	[LoggerMessage(MiddlewareEventId.TenantIdentified + 10, LogLevel.Debug,
		"Resolved tenant ID: {TenantId}")]
	private partial void LogTenantResolved(string tenantId);

	[LoggerMessage(MiddlewareEventId.TenantNotFound + 10, LogLevel.Warning,
		"Tenant access validation failed for tenant {TenantId}")]
	private partial void LogTenantAccessValidationFailed(string tenantId, Exception ex);

	[LoggerMessage(MiddlewareEventId.TenantIdentified + 20, LogLevel.Debug,
		"Tenant access validation passed for tenant {TenantId}")]
	private partial void LogTenantAccessValidationPassed(string tenantId);

	/// <summary>
	/// Resolves tenant context from message headers, context, or default sources.
	/// </summary>
	/// <exception cref="InvalidOperationException"> </exception>
	[SuppressMessage("Style", "RCS1163:Unused parameter",
		Justification = "CancellationToken parameter required for async pattern consistency and future async tenant resolution support")]
	[SuppressMessage("Style", "IDE0060:Remove unused parameter",
		Justification = "CancellationToken parameter required for async pattern consistency and future async tenant resolution support")]
	private Task<TenantContext> ResolveTenantContextAsync(
		IDispatchMessage message,
		IMessageContext context,
		CancellationToken cancellationToken)
	{
		// The configured header item, then the tenant the message itself declares.
		var tenantId = ExtractHeaderValue(context, _options.TenantIdHeader);

		if (string.IsNullOrEmpty(tenantId))
		{
			tenantId = ExtractTenantFromMessage(message);
		}

		// A header or message tenant is caller-asserted. When an authenticated principal carries a tenant claim, that claim is the
		// tenant: an assertion that contradicts it is refused, and its absence is filled from it.
		// A caller stated by the entry point that received this invocation carries the tenant it resolved.
		// That tenant wins, and an asserted tenant that disagrees with it is refused, never silently
		// replaced. The claim check below is then bound to the caller's principal, not to a principal in
		// the items bag.
		var caller = context.GetCallerFeature();
		if (caller is { TenantId: { Length: > 0 } callerTenant })
		{
			if (!string.IsNullOrEmpty(tenantId) && !string.Equals(tenantId, callerTenant, StringComparison.Ordinal))
			{
				var disagreement = TenantClaimBinding.Mismatch();
				LogTenantAccessValidationFailed(tenantId, disagreement);
				throw disagreement;
			}

			tenantId = callerTenant;
		}

		var authenticatedTenant = caller is not null
			? TenantClaimBinding.ClaimedTenant(caller.Principal)
			: ExtractAuthenticatedTenant(context);
		if (authenticatedTenant is not null)
		{
			if (!string.IsNullOrEmpty(tenantId) && !string.Equals(tenantId, authenticatedTenant, StringComparison.Ordinal))
			{
				var mismatch = TenantClaimBinding.Mismatch();
				LogTenantAccessValidationFailed(tenantId, mismatch);
				throw mismatch;
			}

			tenantId = authenticatedTenant;
		}

		// Only resolution says whether the tenant was merely defaulted; an inbound item of that name is not trusted.
		context.RemoveItem(TenantClaimBinding.DefaultedTenantItem);

		if (string.IsNullOrEmpty(tenantId))
		{
			// A required tenant that does not resolve must not silently become the default tenant.
			if (_tenantRequired)
			{
				var required = new TenantRequiredException();
				LogTenantIdentificationFailed(message.GetType().Name, required);
				throw required;
			}

			if (!string.IsNullOrEmpty(_options.DefaultTenantId))
			{
				tenantId = _options.DefaultTenantId;
				LogUsingDefaultTenant(tenantId);

				// Authentication later in the pipeline may replace a defaulted tenant with the principal's claim.
				context.SetItem(TenantClaimBinding.DefaultedTenantItem, _options.TenantIdHeader ?? string.Empty);
			}
		}

		// Validate that we have a tenant ID
		if (string.IsNullOrEmpty(tenantId))
		{
			var exception = new InvalidOperationException(
				Resources.TenantIdentityMiddleware_NoTenantIdentifierFound);
			LogTenantIdentificationFailed(message.GetType().Name, exception);
			throw exception;
		}

		// A padded identifier is refused whatever supplied it -- header, message, claim or default -- and
		// whether or not format validation is enabled: it is answered exactly as an identifier that fails
		// the configured pattern is, never trimmed and never replaced by the default tenant.
		if (TenantId.HasSurroundingWhitespace(tenantId))
		{
			var malformed = TenantClaimBinding.InvalidFormat(tenantId);
			LogTenantAccessValidationFailed(tenantId, malformed);
			throw malformed;
		}

		LogTenantResolved(tenantId);

		// Create tenant context with additional metadata
		var tenantContext = new TenantContext(
			tenantId,
			ExtractHeaderValue(context, _options.TenantNameHeader),
			ExtractHeaderValue(context, _options.TenantRegionHeader));

		return Task.FromResult(tenantContext);
	}

	/// <summary>
	/// Checks the FORMAT of the resolved tenant identifier (length and the optional pattern). It is not an access check: access is
	/// established only by binding to an authenticated tenant claim during resolution.
	/// </summary>
	/// <exception cref="UnauthorizedAccessException"> </exception>
	[SuppressMessage("Style", "RCS1163:Unused parameter",
		Justification = "Context and CancellationToken parameters reserved for future custom tenant validation logic and async operations")]
	[SuppressMessage("Style", "IDE0060:Remove unused parameter",
		Justification = "Context and CancellationToken parameters reserved for future custom tenant validation logic and async operations")]
	private Task ValidateTenantAccessAsync(
		TenantContext tenantContext,
		IMessageContext context,
		CancellationToken cancellationToken)
	{
		// Basic validation - ensure tenant ID is valid format
		if (!IsValidTenantId(tenantContext.TenantId))
		{
			var exception = TenantClaimBinding.InvalidFormat(tenantContext.TenantId);
			LogTenantAccessValidationFailed(tenantContext.TenantId, exception);
			throw exception;
		}

		LogTenantAccessValidationPassed(tenantContext.TenantId);

		return Task.CompletedTask;
	}

	/// <summary>
	/// Validates the format of a tenant identifier.
	/// </summary>
	private bool IsValidTenantId(string tenantId)
	{
		if (string.IsNullOrWhiteSpace(tenantId))
		{
			return false;
		}

		// Basic validation - adjust based on your tenant ID format requirements
		if (tenantId.Length < _options.MinTenantIdLength || tenantId.Length > _options.MaxTenantIdLength)
		{
			return false;
		}

		// Check for invalid characters if pattern is specified
		if (_tenantIdPatternRegex is not null &&
			!_tenantIdPatternRegex.Value.IsMatch(tenantId))
		{
			return false;
		}

		return true;
	}

	private static Lazy<Regex>? ResolveTenantIdPatternRegex(string? pattern)
	{
		if (string.IsNullOrEmpty(pattern))
		{
			return null;
		}

		if (TenantIdPatternRegexCache.TryGetValue(pattern, out var cached))
		{
			return cached;
		}

		var lazy = new Lazy<Regex>(
			// No RegexOptions.Compiled: under Native AOT it emits no runtime IL (falls back to the
			// interpreter — zero benefit) while adding JIT cost on other runtimes for a cached regex.
			// A 1s matchTimeout bounds a pathological (ReDoS) consumer-supplied pattern.
			() => new Regex(pattern, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)),
			LazyThreadSafetyMode.ExecutionAndPublication);

		// Bounded cache: skip caching when full to prevent unbounded memory growth
		if (TenantIdPatternRegexCache.Count < MaxCacheEntries)
		{
			TenantIdPatternRegexCache.TryAdd(pattern, lazy);
		}

		return lazy;
	}

	/// <summary>
	/// Sets tenant context in the message context for downstream access.
	/// </summary>
	private void SetTenantContext(IMessageContext context, TenantContext tenantContext)
	{
		// The identity feature is the single source the read side actually consults: IMessageContext's
		// GetTenantId() reads GetIdentityFeature()?.TenantId, and that is what the outbox write path uses
		// when it stamps a message's tenant. Writing only the Items entries below left every one of those
		// readers seeing no tenant at all, so a tenant this middleware had successfully resolved never
		// reached the message it was resolved for. The Items entries are kept: they are the
		// header-propagation surface and may have readers of their own.
		context.GetOrCreateIdentityFeature().TenantId = tenantContext.TenantId;

		// Set tenant properties in context for downstream middleware
		context.SetItem("TenantId", tenantContext.TenantId);

		if (!string.IsNullOrEmpty(tenantContext.TenantName))
		{
			context.SetItem("TenantName", tenantContext.TenantName);
		}

		if (!string.IsNullOrEmpty(tenantContext.TenantRegion))
		{
			context.SetItem("TenantRegion", tenantContext.TenantRegion);
		}

		// Set in headers for outbound propagation if header names are configured
		if (!string.IsNullOrEmpty(_options.TenantIdHeader))
		{
			context.SetItem(_options.TenantIdHeader, tenantContext.TenantId);
		}

		if (!string.IsNullOrEmpty(_options.TenantNameHeader) && !string.IsNullOrEmpty(tenantContext.TenantName))
		{
			context.SetItem(_options.TenantNameHeader, tenantContext.TenantName);
		}

		if (!string.IsNullOrEmpty(_options.TenantRegionHeader) && !string.IsNullOrEmpty(tenantContext.TenantRegion))
		{
			context.SetItem(_options.TenantRegionHeader, tenantContext.TenantRegion);
		}
	}

	/// <summary>
	/// Creates a logging scope with tenant information.
	/// </summary>
	private IDisposable? CreateTenantLoggingScope(TenantContext tenantContext)
	{
		return TenantLogScope(
			_logger,
			tenantContext.TenantId,
			tenantContext.TenantName ?? string.Empty,
			tenantContext.TenantRegion ?? string.Empty);
	}

	/// <summary>
	/// Internal structure to hold tenant context during processing.
	/// </summary>
	private readonly record struct TenantContext(
		string TenantId,
		string? TenantName,
		string? TenantRegion);
}
