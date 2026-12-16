// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;

using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Delivery.Pipeline;
using Excalibur.Dispatch.Diagnostics;
using Excalibur.Dispatch.Middleware;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Excalibur.Dispatch.Configuration;

/// <summary>
/// Fluent builder for configuring message processing pipelines.
/// </summary>
public sealed partial class PipelineBuilder : IPipelineBuilder
{
	private readonly IServiceProvider _serviceProvider;
	private readonly List<MiddlewareRegistration> _middlewares = [];
	private readonly IMiddlewareApplicabilityStrategy? _applicabilityStrategy;
	private MessageKinds? _messageKinds;
	private string? _diagnosticProfileName;
	private IReadOnlyList<IDispatchMiddleware> _resolvedMiddleware = [];

	/// <summary>
	/// Initializes a new instance of the <see cref="PipelineBuilder"/> class.
	/// Creates a new pipeline builder.
	/// </summary>
	public PipelineBuilder(
		string name,
		IServiceProvider serviceProvider,
		IMiddlewareApplicabilityStrategy? applicabilityStrategy = null)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(name);
		ArgumentNullException.ThrowIfNull(serviceProvider);

		Name = name;
		_serviceProvider = serviceProvider;
		_applicabilityStrategy = applicabilityStrategy;
	}

	/// <inheritdoc />
	public string Name { get; }

	internal bool HasMiddlewareRegistered => _middlewares.Count > 0;

	internal IReadOnlyList<Type> ConfiguredMiddlewareTypes =>
		_middlewares
			.Select(static registration => registration.Type)
			.Where(static type => type is not null)
			.Cast<Type>()
			.ToArray();

	/// <summary>
	/// Gets the middleware instances resolved by the most recent <see cref="Build"/> call.
	/// This is the canonical resolve-safe materialization (unregistered/unconstructable
	/// profile middleware are skipped), reused by the dispatcher's invoker so there is a
	/// single resolution path.
	/// </summary>
	internal IReadOnlyList<IDispatchMiddleware> ResolvedMiddleware => _resolvedMiddleware;

	/// <inheritdoc />
	public IPipelineBuilder Use<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TMiddleware>()
		where TMiddleware : IDispatchMiddleware
	{
		var capturedKinds = _messageKinds;
		_middlewares.Add(new MiddlewareRegistration(
			typeof(TMiddleware),
			capturedKinds.HasValue
				? sp => new MessageKindFilteringMiddleware(
					sp.GetRequiredService<TMiddleware>(), capturedKinds.Value)
				: static sp => sp.GetRequiredService<TMiddleware>(),
			stage: null,
			condition: null,
			MiddlewareCriticality.Required));
		return this;
	}

	/// <inheritdoc />
	public IPipelineBuilder Use(Func<IServiceProvider, IDispatchMiddleware> middlewareFactory)
	{
		ArgumentNullException.ThrowIfNull(middlewareFactory);

		var capturedKinds = _messageKinds;
		_middlewares.Add(new MiddlewareRegistration(
			type: null,
			capturedKinds.HasValue
				? sp => new MessageKindFilteringMiddleware(
					middlewareFactory(sp), capturedKinds.Value)
				: middlewareFactory,
			stage: null,
			condition: null,
			MiddlewareCriticality.Required));
		return this;
	}

	internal IPipelineBuilder UseDeferredMetadata(
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] Type middlewareType,
		IDispatchMiddleware metadata)
	{
		var capturedKinds = _messageKinds;
		var filteredMetadata = capturedKinds.HasValue
			? new MessageKindFilteringMiddleware(metadata, capturedKinds.Value & metadata.ApplicableMessageKinds)
			: metadata;
		_middlewares.Add(new MiddlewareRegistration(middlewareType,
			_ => filteredMetadata,
			stage: null, condition: null, MiddlewareCriticality.Required, isDeferredMetadata: true));
		return this;
	}

	/// <summary>
	/// Registers middleware from a factory while retaining the middleware's type.
	/// </summary>
	/// <param name="middlewareType"> The middleware type the factory resolves. </param>
	/// <param name="middlewareFactory"> The factory that resolves the middleware. </param>
	/// <returns> This builder. </returns>
	/// <remarks>
	/// The public factory overload cannot know what it will produce, so a middleware that fails to
	/// resolve can only be reported anonymously. Callers that already hold the type use this
	/// instead, so an unresolvable entry is named in the failure rather than described as
	/// factory-supplied — which tells a consumer nothing about what to register.
	/// </remarks>
	internal IPipelineBuilder Use(
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] Type middlewareType,
		Func<IServiceProvider, IDispatchMiddleware> middlewareFactory)
	{
		ArgumentNullException.ThrowIfNull(middlewareType);
		ArgumentNullException.ThrowIfNull(middlewareFactory);

		var capturedKinds = _messageKinds;
		_middlewares.Add(new MiddlewareRegistration(
			middlewareType,
			capturedKinds.HasValue
				? sp => new MessageKindFilteringMiddleware(
					middlewareFactory(sp), capturedKinds.Value)
				: middlewareFactory,
			stage: null,
			condition: null,
			MiddlewareCriticality.Required));
		return this;
	}

	/// <inheritdoc />
	public IPipelineBuilder UseAt<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TMiddleware>(
		DispatchMiddlewareStage stage)
		where TMiddleware : IDispatchMiddleware
	{
		var capturedKinds = _messageKinds;
		_middlewares.Add(new MiddlewareRegistration(
			typeof(TMiddleware),
			capturedKinds.HasValue
				? sp => new MessageKindFilteringMiddleware(
					sp.GetRequiredService<TMiddleware>(), capturedKinds.Value)
				: static sp => sp.GetRequiredService<TMiddleware>(),
			stage,
			condition: null,
			MiddlewareCriticality.Required));
		return this;
	}

	/// <inheritdoc />
	public IPipelineBuilder UseWhen<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TMiddleware>(
		Func<IServiceProvider, bool> condition)
		where TMiddleware : IDispatchMiddleware
	{
		ArgumentNullException.ThrowIfNull(condition);

		var capturedKinds = _messageKinds;
		_middlewares.Add(new MiddlewareRegistration(
			typeof(TMiddleware),
			capturedKinds.HasValue
				? sp => new MessageKindFilteringMiddleware(
					sp.GetRequiredService<TMiddleware>(), capturedKinds.Value)
				: static sp => sp.GetRequiredService<TMiddleware>(),
			stage: null,
			condition,
			MiddlewareCriticality.Required));
		return this;
	}

	/// <inheritdoc />
	public IPipelineBuilder ForMessageKinds(MessageKinds messageKinds)
	{
		_messageKinds = messageKinds;
		return this;
	}

	/// <inheritdoc />
	public IPipelineBuilder UseProfile(string profileName)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(profileName);

		// Look up profile from registry (would be injected)
		var registry = _serviceProvider.GetService<IPipelineProfileRegistry>() ?? throw new InvalidOperationException(
				Resources.PipelineBuilder_ProfileRegistryNotRegistered);

		var profile = registry.GetProfile(profileName) ??
			throw new ArgumentException(
				string.Format(
					CultureInfo.CurrentCulture,
					Resources.PipelineBuilder_ProfileNotFoundFormat,
					profileName),
				nameof(profileName));

		return UseProfile(profile);
	}

	/// <inheritdoc />
	public IPipelineBuilder UseProfile(IPipelineProfile profile)
	{
		ArgumentNullException.ThrowIfNull(profile);

		// A profile is a baseline. Selecting one replaces what an earlier selection seated and keeps every
		// middleware added explicitly, whichever was configured first: clearing those would discard a
		// control the caller asked for, with nothing raised.
		_ = _middlewares.RemoveAll(static registration => registration.FromProfile);
		_diagnosticProfileName = profile.Name;

		// The gap this comment used to describe is closed. Criticality is now carried on the
		// profile's own entries, so a profile declares at authoring time whether an entry may
		// be omitted, and the fail-closed path in Build() is reachable from a profile.
		//
		// Criticality is NOT inferred from the profile's strictness flag, and must not be:
		// IsStrict is also the registry's auto-selection priority key, so making it
		// load-bearing here would silently re-route message selection for every existing
		// host. That was the reason the obvious fix was rejected; carrying criticality on the
		// entry is what avoids it.
		// Entries arrive from a public interface, so they may have been produced without running
		// MiddlewareEntry's constructor - a default value, or an unfilled array slot. Those carry a
		// null type and MiddlewareCriticality.Unspecified, and admitting one would let an unstated
		// criticality decide silently whether a middleware may be skipped. Every entry is validated
		// here, at the single point where declared entries become registrations.
		var entries = profile.MiddlewareEntries;

		for (var index = 0; index < entries.Count; index++)
		{
			var entry = entries[index];

			MiddlewareEntryValidation.ValidateEntry(in entry, profile.Name, index);

			var middlewareType = entry.MiddlewareType;

			_middlewares.Add(new MiddlewareRegistration(
				middlewareType,
				sp => sp.GetService(middlewareType) as IDispatchMiddleware,
				stage: null,
				condition: null,
				entry.Criticality) { FromProfile = true });
		}

		return this;
	}

	/// <inheritdoc />
	public IPipelineBuilder Clear()
	{
		_middlewares.Clear();
		_diagnosticProfileName = null;
		return this;
	}

	/// <inheritdoc />
	/// <remarks>
	/// Composition happens inside a dependency-injection scope. Every middleware this framework seats is
	/// registered <see cref="ServiceLifetime.Scoped"/>, and the provider a pipeline is composed from is
	/// the root -- a singleton factory is handed the root by definition. Resolving a scoped service there
	/// is refused outright under <see cref="ServiceProviderOptions.ValidateScopes"/> and succeeds silently
	/// without it, which is the worse half: one middleware graph, and everything it was constructed with,
	/// shared by every dispatch for the life of the process.
	/// Probe dependencies must support synchronous disposal. For async-only disposable dependencies,
	/// register through <c>UseDeferred</c> with explicit stage and message-kind metadata instead.
	/// </remarks>
	public IDispatchPipeline Build()
	{
		// Unconditionally, because the root cannot be recognised by inspection: the provider handed to a
		// singleton factory is the root ENGINE scope, which implements IServiceScope exactly as a real
		// child scope does. A guard that skipped this when the provider "already is a scope" would
		// therefore skip it precisely on the path that needs it. A scope nested inside a genuine child
		// scope costs one allocation at start-up and resolves the same services.
		var owned = _serviceProvider.GetService<IServiceScopeFactory>()?.CreateScope();
		var ambient = owned is null
			? (_serviceProvider.GetService(typeof(IDispatchAmbientScopeAccessor)) as IDispatchAmbientScopeAccessor)?.CurrentServiceProvider
			: null;

		try
		{
			return BuildFrom(owned?.ServiceProvider ?? ambient ?? _serviceProvider, owned is not null || ambient is not null);
		}
		finally
		{
			owned?.Dispose();
		}
	}

	private IDispatchPipeline BuildFrom(IServiceProvider resolutionProvider, bool hasProbeScope)
	{
		// Resolve all middleware instances
		var resolvedMiddleware = new List<IDispatchMiddleware>();
		List<(Type? Type, string Reason)>? unresolvedRequired = null;

		// Decides, per middleware type, whether an instance resolved here may be reused by every dispatch
		// or must be resolved per dispatch. Availability cannot establish root safety. Deferred entries
		// carry explicit metadata and do not activate their real middleware during composition.
		var scopeResolver = new HandlerScopeResolver(_serviceProvider);

		foreach (var registration in _middlewares)
		{
			// Check condition if present
			if (registration.Condition != null && !registration.Condition(resolutionProvider))
			{
				continue;
			}

			var requiresScope = registration.IsDeferredMetadata
				|| registration.Type is null || scopeResolver.RequiresScope(registration.Type);
			if (requiresScope && !hasProbeScope && !registration.IsDeferredMetadata)
			{
				if (registration.Criticality == MiddlewareCriticality.Required)
				{
					(unresolvedRequired ??= []).Add((registration.Type,
						"No composition scope is available. Supply a scope factory or ambient scope, or use UseDeferred with explicit stage and message-kind metadata."));
				}
				else
				{
					LogSkippedMiddleware(resolutionProvider, registration.Type, "No composition scope is available");
				}
				continue;
			}

			// After scope safety has been established, a middleware entry can still fail to
			// materialize in these ways. Both follow the entry's declared criticality:
			//
			//   null result       the service is not registered at all
			//   activation throw  the service is registered but a required constructor
			//                     dependency is not (the container throws while activating
			//                     it, even where the C# parameter is nullable)
			//
			// Optional entries are skipped and logged, as before. Required entries are
			// collected and reported together after the loop, so a consumer sees every
			// missing registration at once instead of fixing them one build at a time.
			//
			// The catch stays scoped to the activation path: it only swallows for Optional
			// entries, and the only Optional entries are profile-sourced ones resolved via
			// GetService, which throws for no other reason.
			IDispatchMiddleware? middleware;
			try
			{
				middleware = registration.Factory(resolutionProvider);
			}
			catch (InvalidOperationException ex)
			{
				if (registration.Criticality == MiddlewareCriticality.Required)
				{
					(unresolvedRequired ??= []).Add((registration.Type, ex.Message));
					continue;
				}

				LogSkippedMiddleware(resolutionProvider, registration.Type);
				continue;
			}

			if (middleware is null)
			{
				if (registration.Criticality == MiddlewareCriticality.Required)
				{
					(unresolvedRequired ??= []).Add(
						(registration.Type, Resources.PipelineBuilder_MiddlewareNotRegistered));
					continue;
				}

				LogSkippedMiddleware(resolutionProvider, registration.Type);
				continue;
			}

			// The instance just resolved proves the registration can be materialized, and carries the
			// stage and applicable-kinds metadata ordering and filtering need before any dispatch exists.
			// Whether it may also SERVE every dispatch is a separate question, and the container answers
			// it: a middleware the container would hand out fresh per scope must not be held here, because
			// this pipeline is a singleton. Those entries become a per-dispatch resolver instead, and the
			// instance resolved above is released with the composition scope.
			IDispatchMiddleware entry;
			if (requiresScope)
			{
				entry = new ScopeResolvedMiddleware(
					registration.Type ?? MiddlewareIdentity.TypeOf(middleware),
					registration.Factory,
					middleware.Stage,
					middleware.ApplicableMessageKinds,
					scopeResolver,
					_serviceProvider,
					registration.Criticality,
					registration.Type is not null);
			}
			else if (hasProbeScope && registration.Type is not null)
			{
				// Held by this singleton pipeline for its whole lifetime, so it must come from the ROOT
				// provider -- never from the composition scope, which Build() disposes on return. A transient
				// (or any disposable) middleware resolved there would be disposed and then invoked on every
				// dispatch. The walk above has proven the type root-safe, so resolving it from root cannot
				// capture a scoped dependency. This is how convention middleware lives in ASP.NET Core:
				// constructed once from the application's services, for the application's lifetime.
				var rootMiddleware = registration.Factory(_serviceProvider);
				if (rootMiddleware is null)
				{
					if (registration.Criticality == MiddlewareCriticality.Required)
					{
						(unresolvedRequired ??= []).Add(
							(registration.Type, Resources.PipelineBuilder_MiddlewareNotRegistered));
					}
					else
					{
						LogSkippedMiddleware(_serviceProvider, registration.Type);
					}
					continue;
				}
				entry = rootMiddleware;
			}
			else
			{
				entry = middleware;
			}

			// Apply a registration-time stage override (UseAt<T>(stage)) by decoration. It must not be
			// written onto the middleware instance: middleware is typically a DI singleton shared by every
			// pipeline, so assigning its stage would leak this registration's ordering into all of them.
			resolvedMiddleware.Add(
				registration.Stage.HasValue
					? new StageOverrideMiddleware(entry, registration.Stage.Value)
					: entry);
		}

		// Fail closed once, naming every Required middleware that could not be materialized
		// and the service each one needs. Reported before the pipeline is cached so a failed
		// Build() cannot leave a partially-resolved pipeline behind for the invoker to use.
		if (unresolvedRequired is not null)
		{
			throw new InvalidOperationException(BuildUnresolvedRequiredMessage(unresolvedRequired));
		}

		// Cache the resolved instances so the dispatcher's invoker can reuse this single
		// resolution path rather than re-resolving (which would re-trigger the throws).
		// Verify BEFORE publishing the list. Both consumers read this field -- the pipeline, and the
		// invoker the dispatcher actually executes -- so this is the one point that covers both, and
		// it does not depend on anyone constructing a DispatchPipeline. Assigning the RESULT is what
		// makes the check inseparable from the value: removing it removes the expression being
		// assigned, rather than deleting a statement that reviewers may not miss.
		// The strategy is the one the pipeline below is handed, so the population verified here is the
		// population that executes -- including the per-message-kind filtering it performs.
		var applicability = _applicabilityStrategy ?? new DefaultMiddlewareApplicabilityStrategy();
		_resolvedMiddleware = TenantOrderingRule.Verified(resolvedMiddleware, applicability);

		// Create pipeline with resolved middleware
		return new DispatchPipeline(resolvedMiddleware, applicability);
	}

	private string BuildUnresolvedRequiredMessage(
		IReadOnlyList<(Type? Type, string Reason)> unresolved)
	{
		var details = new StringBuilder();

		for (var i = 0; i < unresolved.Count; i++)
		{
			var (middlewareType, reason) = unresolved[i];

			_ = details
				.Append(Environment.NewLine)
				.AppendFormat(
					CultureInfo.CurrentCulture,
					Resources.PipelineBuilder_RequiredMiddlewareUnresolvedEntryFormat,
					middlewareType?.FullName
						?? middlewareType?.Name
						?? Resources.PipelineBuilder_FactoryProvidedMiddleware,
					reason);
		}

		_ = details.Append(Environment.NewLine);

		return string.Format(
			CultureInfo.CurrentCulture,
			Resources.PipelineBuilder_RequiredMiddlewareUnresolvedFormat,
			Name,
			unresolved.Count,
			details.ToString());
	}

	private void LogSkippedMiddleware(IServiceProvider serviceProvider, Type? middlewareType,
		string reason = "not registered in the service provider")
	{
		if (middlewareType is null)
		{
			return;
		}

		var logger = serviceProvider.GetService<ILoggerFactory>()?.CreateLogger<PipelineBuilder>();
		if (logger is not null)
		{
			LogPipelineMiddlewareSkipped(logger, middlewareType.FullName ?? middlewareType.Name, _diagnosticProfileName ?? Name, reason);
		}
	}

	/// <summary>
	/// Internal registration for middleware with metadata.
	/// </summary>
	private sealed class MiddlewareRegistration(
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] Type? type,
		Func<IServiceProvider, IDispatchMiddleware?> factory,
		DispatchMiddlewareStage? stage,
		Func<IServiceProvider, bool>? condition,
		MiddlewareCriticality criticality,
		bool isDeferredMetadata = false)
	{
		/// <summary>
		/// Gets a value indicating whether a profile seated this registration, as opposed to an explicit call.
		/// </summary>
		public bool FromProfile { get; init; }

		/// <summary>
		/// Gets the middleware implementation type, or <see langword="null" /> for a factory registration.
		/// </summary>
		/// <remarks>
		/// Annotated exactly as <c> ServiceDescriptor.ImplementationType </c> is: the type flows into
		/// activation and into the scope walk, so its public constructors must survive trimming. Without
		/// this the walk sees a constructor-less type and mis-classifies it.
		/// </remarks>
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
		public Type? Type { get; } = type;

		public Func<IServiceProvider, IDispatchMiddleware?> Factory { get; } = factory;

		public DispatchMiddlewareStage? Stage { get; } = stage;

		public Func<IServiceProvider, bool>? Condition { get; } = condition;

		/// <summary>
		/// Gets a value indicating whether this entry may be omitted when it cannot be materialized.
		/// </summary>
		public MiddlewareCriticality Criticality { get; } = criticality;

		public bool IsDeferredMetadata { get; } = isDeferredMetadata;
	}

	// Warning, not Debug. A configured pipeline stage that is not present changes what the pipeline
	// does, and the omission is otherwise undetectable: the dispatch succeeds, nothing throws, and the
	// stage simply never runs. Debug is the one level at which that goes unseen in every normal
	// production configuration, which makes it the level at which this particular fact is useless.
	// A deliberate omission costs one suppressible warning; an accidental one is now visible.
	[LoggerMessage(CoreEventId.InvokerMiddlewareSkipped, LogLevel.Warning,
		"Skipping configured pipeline middleware {MiddlewareType} in profile {ProfileName}: {Reason}. "
		+ "This stage will not run. Check service registration and scope support, or remove it from the profile.")]
	private static partial void LogPipelineMiddlewareSkipped(ILogger logger, string middlewareType, string profileName, string reason);
}
