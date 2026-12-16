// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;

using Excalibur.Compliance;
using Excalibur.Compliance.Encryption;
using Excalibur.Compliance.CryptoShredding;
using Excalibur.Compliance.Erasure;
using Excalibur.Compliance.Erasure.DependencyInjection;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Extension methods for configuring GDPR erasure services.
/// </summary>
public static class ErasureServiceCollectionExtensions
{
	/// <summary>
	/// Adds GDPR erasure services to the service collection.
	/// </summary>
	/// <param name="services"> The service collection. </param>
	/// <param name="configureOptions"> Optional configuration action. </param>
	/// <returns> The service collection for chaining. </returns>
	public static IServiceCollection AddGdprErasure(
		this IServiceCollection services,
		Action<ErasureOptions>? configureOptions = null)
	{
		// Configure options
		var optionsBuilder = services.AddOptions<ErasureOptions>();
		if (configureOptions is not null)
		{
			_ = optionsBuilder.Configure(configureOptions);
		}

		// Validate options on startup
		_ = optionsBuilder
			.ValidateOnStart();

		RegisterGdprErasureCore(services);

		return services;
	}

	/// <summary>
	/// Adds GDPR erasure services using an <see cref="IConfiguration"/> section.
	/// </summary>
	/// <param name="services"> The service collection. </param>
	/// <param name="configuration"> The configuration section to bind to <see cref="ErasureOptions"/>. </param>
	/// <returns> The service collection for chaining. </returns>
	public static IServiceCollection AddGdprErasure(
		this IServiceCollection services,
		IConfiguration configuration)
	{
		ArgumentNullException.ThrowIfNull(configuration);

		_ = services.AddOptions<ErasureOptions>()
			.Bind(configuration)
			.ValidateOnStart();

		// Registered only on this overload, because it is the only one that knows which section was bound.
		// A renamed key is ignored by the binder rather than reported, so without this a host keeps running
		// on the default while its configuration says otherwise.
		services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<ErasureOptions>>(
			new ErasureRenamedConfigurationKeyValidator(configuration)));

		RegisterGdprErasureCore(services);

		return services;
	}

	/// <summary>
	/// Adds the in-memory erasure store for development and testing.
	/// </summary>
	/// <param name="services"> The service collection. </param>
	/// <returns> The service collection for chaining. </returns>
	/// <remarks> This store is NOT suitable for production use. Use AddSqlServerErasureStore for production deployments. </remarks>
	public static IServiceCollection AddInMemoryErasureStore(this IServiceCollection services)
	{
		_ = services.AddDataSubjectHashing();
		// The store's constructor REQUIRES the ambient context, and it is registered here by type, so
		// resolution must always succeed. TryAdd keeps a host's own context: the framework default is a
		// single-tenant context, and the multi-tenancy composition replaces it with the resolver-driven one.
		_ = services.AddDefaultTenantContext();

		// The claim lapse must be decided against a clock NO CALLER CAN SUPPLY -- the SQL providers use the
		// database's own clock inside the claiming statement, and this store needs the same property. TryAdd
		// so a host that has registered a test clock keeps it, which is what makes the lapse arms able to
		// advance time without waiting for it.
		services.TryAddSingleton(TimeProvider.System);
		services.TryAddSingleton<InMemoryErasureStore>();
		services.TryAddSingleton<IErasureStore>(sp => sp.GetRequiredService<InMemoryErasureStore>());
		services.TryAddSingleton<IErasureCertificateStore>(sp => sp.GetRequiredService<InMemoryErasureStore>());
		services.TryAddSingleton<IErasureQueryStore>(sp => sp.GetRequiredService<InMemoryErasureStore>());

		// The destruction ledger. Registered from the SAME store instance, so a deployment cannot end up
		// with a ledger that is not the one the erasure writes to -- which would silently separate the
		// record from the read that depends on it.
		services.TryAddSingleton<IKeyDestructionLedger>(sp => sp.GetRequiredService<InMemoryErasureStore>());

		// The MINT ledger, from the SAME store instance and for the same reason one layer over: the
		// erasure enumerates the handles this ledger recorded, so a deployment whose mint ledger is a
		// different object from the one the write path recorded into would have an erasure that
		// enumerates nothing and certifies anyway. Resolving both from one instance makes that
		// inexpressible rather than merely unlikely.
		services.TryAddSingleton<IKeyMintLedger>(sp => sp.GetRequiredService<InMemoryErasureStore>());

		// THE VOLATILITY IS ANNOUNCED BY THE NAME OF THIS CALL, so the acknowledgement is registered here
		// rather than demanded of the caller. This store holds its mint rows in memory, so an erasure run
		// after a restart enumerates NOTHING for a data subject -- it would destroy only the handles it can
		// derive from declared retentions and certify over the rest. Startup refuses a NON-durable mint
		// ledger whose volatility is not stated, and a consumer who typed AddInMemoryErasureStore() has
		// stated it: that is the same thing UseInMemoryDatabase and AddDeveloperSigningCredential do, and a
		// framework cannot detect production to do better.
		//
		// THE TRADE, stated because it is a real one and not free: this makes the refusal unreachable for
		// the composition most likely to reach production by accident. What stands in its place is a
		// Critical log emitted at EVERY startup naming the consequence, which is not conditional on this
		// registration -- the guard logs first and refuses second. A durable store is one call away
		// (AddPostgresErasureStore, AddSqlServerErasureStore) and neither logs anything.
		services.TryAddSingleton(new NonDurableErasureLedgerAcknowledged());
		return services;
	}

	/// <summary>
	/// Adds legal hold services to the service collection.
	/// </summary>
	/// <param name="services"> The service collection. </param>
	/// <returns> The service collection for chaining. </returns>
	/// <remarks> Legal holds support GDPR Article 17(3) exceptions that block erasure when data must be retained for legal reasons. </remarks>
	public static IServiceCollection AddLegalHoldService(this IServiceCollection services)
	{
		_ = services.AddDataSubjectHashing(); // LegalHoldService requires IDataSubjectHasher (B3 — standalone path).
		services.TryAddScoped<ILegalHoldService, LegalHoldService>();
		return services;
	}

	/// <summary>
	/// Declares that this deployment operates no legal holds, and supplies the legal-hold service that
	/// says so.
	/// </summary>
	/// <param name="services"> The service collection. </param>
	/// <returns> The service collection for chaining. </returns>
	/// <remarks>
	/// <para>
	/// <b>Call this only if it is true.</b> Erasure is irreversible and consults legal holds before it
	/// proceeds, so it requires a legal-hold service rather than treating an absent one as "no holds" —
	/// that made a deployment nobody had finished wiring indistinguishable from one that genuinely has
	/// none, and the first silently skipped the check. This method is how a deployment states the second
	/// case deliberately.
	/// </para>
	/// <para>
	/// <b>Nothing registers this for you, and that is deliberate.</b> Startup validation answers "are
	/// holds enforced?" by asking whether a legal-hold service is registered at all. If the framework
	/// registered this one by default, that question would answer yes in every application ever built and
	/// the check could never fail — so the absence of holds has to be something a person wrote a line to
	/// say, which is exactly this line.
	/// </para>
	/// <para>
	/// Holds cannot be created or released through the resulting service; it reports that none exist and
	/// refuses to record one, because a hold this deployment will never enforce is worse than a refusal.
	/// If holds are needed, call <see cref="AddLegalHoldService"/> with a legal-hold store instead.
	/// </para>
	/// </remarks>
	public static IServiceCollection AddNoLegalHolds(this IServiceCollection services)
	{
		ArgumentNullException.ThrowIfNull(services);

		// Deliberately NOT TryAdd. A real legal-hold service already registered would win a TryAdd race
		// silently, leaving a deployment that asked for "no holds" quietly enforcing them, or the reverse
		// depending on call order. An explicit declaration should be unambiguous, so this replaces.
		// The registration IS the declaration. Startup validation asks whether a legal-hold service is
		// registered and erasure needs one to call, so there is no separate flag to set and no way to
		// make the declaration without supplying the service that honours it.
		services.AddScoped<ILegalHoldService, NoLegalHoldsService>();
		return services;
	}

	/// <summary>
	/// Adds the in-memory legal hold store for development and testing.
	/// </summary>
	/// <param name="services"> The service collection. </param>
	/// <returns> The service collection for chaining. </returns>
	/// <remarks> This store is NOT suitable for production use. Use AddSqlServerLegalHoldStore for production deployments. </remarks>
	public static IServiceCollection AddInMemoryLegalHoldStore(this IServiceCollection services)
	{
		// The store's constructor REQUIRES the ambient context, and it is registered here by type, so
		// resolution must always succeed. TryAdd keeps a host's own context: the framework default is a
		// single-tenant context, and the multi-tenancy composition replaces it with the resolver-driven one.
		_ = services.AddDefaultTenantContext();
		services.TryAddSingleton<InMemoryLegalHoldStore>();
		services.TryAddSingleton<ILegalHoldStore>(sp => sp.GetRequiredService<InMemoryLegalHoldStore>());
		services.TryAddSingleton<ILegalHoldQueryStore>(sp => sp.GetRequiredService<InMemoryLegalHoldStore>());
		return services;
	}

	/// <summary>
	/// Adds data inventory services for discovering personal data locations.
	/// </summary>
	/// <param name="services"> The service collection. </param>
	/// <returns> The service collection for chaining. </returns>
	/// <remarks> Data inventory supports automatic discovery from [PersonalData] attributes and manual registration for GDPR RoPA compliance. </remarks>
	public static IServiceCollection AddDataInventoryService(this IServiceCollection services)
	{
		_ = services.AddDataSubjectHashing(); // DataInventoryService requires IDataSubjectHasher (B3 — standalone path).
		services.TryAddScoped<IDataInventoryService, DataInventoryService>();
		return services;
	}

	/// <summary>
	/// Adds the in-memory data inventory store for development and testing.
	/// </summary>
	/// <param name="services"> The service collection. </param>
	/// <returns> The service collection for chaining. </returns>
	/// <remarks> This store is NOT suitable for production use. Use AddSqlServerDataInventoryStore for production deployments. </remarks>
	public static IServiceCollection AddInMemoryDataInventoryStore(this IServiceCollection services)
	{
		// The store's constructor REQUIRES both the ambient context and the tenant-context options, and it is
		// registered here by type, so both must resolve. AddDefaultTenantContext registers the single-tenant
		// default context and the TenantContextOptions binding; TryAdd keeps a host's own context, which the
		// multi-tenancy composition replaces with the resolver-driven one.
		_ = services.AddDefaultTenantContext();
		services.TryAddSingleton(sp => new InMemoryDataInventoryStore(
			sp.GetRequiredService<Excalibur.Dispatch.ITenantContext>(),
			sp.GetRequiredService<IOptions<Excalibur.Dispatch.TenantContextOptions>>(),
			sp.GetService<IDataSubjectHasher>()));
		services.TryAddSingleton<IDataInventoryStore>(sp => sp.GetRequiredService<InMemoryDataInventoryStore>());
		services.TryAddSingleton<IDataInventoryQueryStore>(sp => sp.GetRequiredService<InMemoryDataInventoryStore>());
		return services;
	}

	/// <summary>
	/// Adds the erasure verification service for defense-in-depth verification.
	/// </summary>
	/// <param name="services"> The service collection. </param>
	/// <returns> The service collection for chaining. </returns>
	/// <remarks>
	/// <para>Verification uses multiple methods to confirm erasure:</para>
	/// <list type="bullet">
	/// <item>
	/// <description> KMS key deletion confirmation </description>
	/// </item>
	/// <item>
	/// <description> Audit log verification </description>
	/// </item>
	/// <item>
	/// <description> Decryption failure testing </description>
	/// </item>
	/// </list>
	/// <para>
	/// Requires <see cref="IErasureStore" /> and <see cref="IDataInventoryService" /> to
	/// be registered.
	/// </para>
	/// </remarks>
	public static IServiceCollection AddErasureVerificationService(this IServiceCollection services)
	{
		// Verification reads the data inventory to decide what should have been erased, so it cannot be
		// composed without the inventory service this package also owns. TryAdd throughout, so a consumer's
		// own inventory service still wins.
		_ = services.AddDataInventoryService();
		services.TryAddScoped<IErasureVerificationService, ErasureVerificationService>();
		return services;
	}

	/// <summary>
	/// Adds the erasure scheduler background service for automatic execution of scheduled erasures.
	/// </summary>
	/// <param name="services"> The service collection. </param>
	/// <param name="configureOptions"> Optional configuration action for scheduler options. </param>
	/// <returns> The service collection for chaining. </returns>
	/// <remarks>
	/// <para>This service:</para>
	/// <list type="bullet">
	/// <item>
	/// <description> Polls for erasure requests past their scheduled execution time </description>
	/// </item>
	/// <item>
	/// <description> Executes erasures via <see cref="IErasureService" /> </description>
	/// </item>
	/// <item>
	/// <description> Handles retry logic with exponential backoff for failed erasures </description>
	/// </item>
	/// <item>
	/// <description> Cleans up expired certificates past their retention period </description>
	/// </item>
	/// </list>
	/// <para> Requires <see cref="IErasureStore" /> and <see cref="IErasureService" /> to be registered. </para>
	/// </remarks>
	public static IServiceCollection AddErasureScheduler(
		this IServiceCollection services,
		Action<ErasureSchedulerOptions>? configureOptions = null)
	{
		if (configureOptions is not null)
		{
			_ = services.Configure(configureOptions);
		}
		else
		{
			services.TryAddSingleton(Options.Options.Create(new ErasureSchedulerOptions()));
		}

		if (!services.Any(sd => sd.ServiceType == typeof(ErasureSchedulerBackgroundService)))
		{
			_ = services.AddSingleton<ErasureSchedulerBackgroundService>();
			_ = services.AddSingleton<IHostedService>(sp => sp.GetRequiredService<ErasureSchedulerBackgroundService>());
		}

		return services;
	}

	/// <summary>
	/// Adds the erasure scheduler background service using an <see cref="IConfiguration"/> section.
	/// </summary>
	/// <param name="services"> The service collection. </param>
	/// <param name="configuration"> The configuration section to bind to <see cref="ErasureSchedulerOptions"/>. </param>
	/// <returns> The service collection for chaining. </returns>
	public static IServiceCollection AddErasureScheduler(
		this IServiceCollection services,
		IConfiguration configuration)
	{
		ArgumentNullException.ThrowIfNull(configuration);

		_ = services.AddOptions<ErasureSchedulerOptions>().Bind(configuration).ValidateOnStart();
		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IValidateOptions<ErasureSchedulerOptions>, ErasureSchedulerOptionsValidator>());

		if (!services.Any(sd => sd.ServiceType == typeof(ErasureSchedulerBackgroundService)))
		{
			_ = services.AddSingleton<ErasureSchedulerBackgroundService>();
			_ = services.AddSingleton<IHostedService>(sp => sp.GetRequiredService<ErasureSchedulerBackgroundService>());
		}

		return services;
	}

	/// <summary>
	/// Adds the legal hold expiration background service for automatic release of expired holds.
	/// </summary>
	/// <param name="services"> The service collection. </param>
	/// <param name="configureOptions"> Optional configuration action for expiration options. </param>
	/// <returns> The service collection for chaining. </returns>
	/// <remarks>
	/// <para>This service periodically checks for holds past their expiration date and auto-releases them.</para>
	/// <para> Requires <see cref="ILegalHoldStore" /> to be registered. </para>
	/// </remarks>
	public static IServiceCollection AddLegalHoldExpiration(
		this IServiceCollection services,
		Action<LegalHoldExpirationOptions>? configureOptions = null)
	{
		if (configureOptions is not null)
		{
			_ = services.Configure(configureOptions);
		}
		else
		{
			services.TryAddSingleton(Options.Options.Create(new LegalHoldExpirationOptions()));
		}

		if (!services.Any(sd => sd.ServiceType == typeof(LegalHoldExpirationService)))
		{
			_ = services.AddSingleton<LegalHoldExpirationService>();
			_ = services.AddSingleton<IHostedService>(sp => sp.GetRequiredService<LegalHoldExpirationService>());
		}

		return services;
	}

	/// <summary>
	/// Adds the legal hold expiration background service using an <see cref="IConfiguration"/> section.
	/// </summary>
	/// <param name="services"> The service collection. </param>
	/// <param name="configuration"> The configuration section to bind to <see cref="LegalHoldExpirationOptions"/>. </param>
	/// <returns> The service collection for chaining. </returns>
	public static IServiceCollection AddLegalHoldExpiration(
		this IServiceCollection services,
		IConfiguration configuration)
	{
		ArgumentNullException.ThrowIfNull(configuration);

		_ = services.AddOptions<LegalHoldExpirationOptions>().Bind(configuration).ValidateOnStart();
		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IValidateOptions<LegalHoldExpirationOptions>, LegalHoldExpirationOptionsValidator>());

		if (!services.Any(sd => sd.ServiceType == typeof(LegalHoldExpirationService)))
		{
			_ = services.AddSingleton<LegalHoldExpirationService>();
			_ = services.AddSingleton<IHostedService>(sp => sp.GetRequiredService<LegalHoldExpirationService>());
		}

		return services;
	}

	/// <summary>
	/// Configures GDPR erasure with options from a configuration section.
	/// </summary>
	/// <param name="services"> The service collection. </param>
	/// <param name="configure"> Configuration action to bind options. </param>
	/// <returns> The service collection for chaining. </returns>
	/// <remarks>
	/// Usage:
	/// <code>
	///services.AddGdprErasureFromConfiguration(options =&gt;
	///configuration.GetSection("Compliance:Erasure").Bind(options));
	/// </code>
	/// </remarks>
	public static IServiceCollection AddGdprErasureFromConfiguration(
		this IServiceCollection services,
		Action<ErasureOptions> configure)
	{
		ArgumentNullException.ThrowIfNull(configure);

		_ = services.AddOptions<ErasureOptions>()
			.Configure(configure)
			.ValidateOnStart();

		RegisterGdprErasureCore(services);

		return services;
	}

	// Keyed data-subject pseudonymization. The pepper is validated fail-closed on start so a
	// misconfigured deployment cannot silently pseudonymize identifiers with an unkeyed hash. Registered as a
	// singleton so every erasure/legal-hold/data-inventory consumer hashes a given identifier to the same
	// token. Consumers supply the pepper via Configure<DataSubjectHashingOptions> from a secret manager.
	/// <summary>
	/// Registers the keyed data-subject hasher (<see cref="IDataSubjectHasher"/>) and its fail-closed options
	/// validation. Idempotent (<c>TryAdd</c>) — safe to call from every registration path that resolves a
	/// service or store which pseudonymizes data-subject identifiers (erasure, legal hold, data inventory), so
	/// a standalone legal-hold-only or inventory-only wiring still resolves the hasher.
	/// </summary>
	/// <param name="services"> The service collection. </param>
	/// <returns> The service collection for chaining. </returns>
	/// <remarks>
	/// Consumers supply the secret pepper via <c>Configure&lt;DataSubjectHashingOptions&gt;</c> from a secret
	/// manager / KMS; a missing/weak pepper fails closed at startup.
	/// </remarks>
	public static IServiceCollection AddDataSubjectHashing(this IServiceCollection services)
	{
		ArgumentNullException.ThrowIfNull(services);

		_ = services.AddOptions<DataSubjectHashingOptions>().ValidateOnStart();
		services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<DataSubjectHashingOptions>, DataSubjectHashingOptionsValidator>());
		services.TryAddSingleton<IDataSubjectHasher, HmacDataSubjectHasher>();
		return services;
	}

	private static void RegisterGdprErasureCore(IServiceCollection services)
	{
		// Register cross-property validator (TryAddEnumerable to coexist with DataAnnotation validators)
		services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<ErasureOptions>, ErasureOptionsValidator>());

		// Erasure treats its legal-hold service as optional and SKIPS the hold check when it is absent, so an
		// unwired hold service means every erasure proceeds unchecked. Refuse to start instead: erasure is
		// irreversible, and a deployment that genuinely has no holds declares that explicitly on the options.
		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IValidateOptions<ErasureOptions>, LegalHoldWiringValidator>());

		_ = services.AddDataSubjectHashing();

		// TryAdd default IKeyManagementAdmin so AddGdprErasure works against an
		// otherwise-empty IServiceCollection. The in-memory provider is suitable
		// for development and tests; production deployments register a durable
		// provider (Azure Key Vault, AWS KMS, etc.) which wins via TryAdd
		// precedence.
		// See ComplianceEncryptionBuilder: volatile keys must be an explicit choice, never a silent default.
		services.TryAddSingleton<InMemoryKeyManagementProvider>();
		services.TryAddSingleton<IKeyManagementAdmin>(static sp =>
			sp.GetRequiredService<InMemoryKeyManagementProvider>());
		services.TryAddSingleton<IKeyManagementProvider>(static sp =>
			sp.GetRequiredService<InMemoryKeyManagementProvider>());

		// Register core service with factory to resolve optional dependencies.
		//
		// The legal-hold service is NOT among them. Erasure is irreversible and consults holds before it
		// proceeds, so resolving it optionally is what allowed a deployment nobody had finished wiring to
		// skip the check silently. It is required here; a deployment that operates none declares that with
		// AddNoLegalHolds(), which supplies a service that truthfully reports none. Startup validation
		// still refuses a container that has done neither, so the failure is a startup message rather than
		// a resolution error on the first erasure.
		// The annotated-coverage input is resolved rather than hard-constructed, so the assembly scan is a
		// DEFAULT and not the only possibility. TryAdd leaves an earlier registration in place, which is what
		// lets a host (or a test) supply a deterministic set instead of whatever assemblies happen to be
		// loaded. Behaviour is unchanged for a host that registers nothing: it still gets the reflection scan.
		services.TryAddSingleton<IPersonalDataAnnotationSource>(
			static _ => IPersonalDataAnnotationSource.CreateDefault());

		// The retention registry is registered HERE as well as by the crypto-shredding and
		// declaration registrations, because this service needs it whether or not either of those ran.
		// TryAdd leaves a real declaration set in place; a host that declares none gets an EMPTY registry,
		// which is a value meaning "nothing is retained" rather than an absence meaning "the question was
		// never asked". The two are not interchangeable: an absent registry produced a certificate naming
		// a retention with no handle to release it.
		services.TryAddSingleton<IErasureRetentionRegistry, ErasureRetentionRegistry>();

		// SINGLETON, because recording this instance's declarations is a PER-PROCESS act and the latch
		// that makes it happen once must outlive a scope. It is fired from the scheduler's poll rather
		// than from the executor: fired before this instance's first ERASURE, protection for other
		// instances would begin days after the deploy that created the hazard in a low-volume
		// deployment, and the first post-deploy erasure would be decided by poll timing.
		services.TryAddSingleton<ErasureRetentionAdvanceLatch>();

		services.TryAddScoped<ErasureService>(sp => new ErasureService(
			sp.GetRequiredService<IErasureStore>(),
			sp.GetRequiredService<IKeyManagementAdmin>(),
			sp.GetRequiredService<IOptions<ErasureOptions>>(),
			sp.GetRequiredService<ILogger<ErasureService>>(),
			sp.GetRequiredService<IDataSubjectHasher>(),
			sp.GetRequiredService<ILegalHoldService>(),
			sp.GetService<IDataInventoryService>(),
			sp.GetService<IKeyEscrowService>(),
			sp.GetRequiredService<IPersonalDataAnnotationSource>(),
			sp.GetRequiredService<IErasureRetentionRegistry>(),
			sp.GetRequiredService<IKeyMintLedger>(),
			sp.GetServices<IErasureContributor>(),
			// OPTIONAL: a store with no deployment-wide retention record hands null, and the staleness
			// gate then passes everything -- correct for a single-process deployment, where no other
			// instance can hold a view this one is behind. That is an assumption about the deployment, so
			// over any store but the in-memory one the gate logs a warning on each erasure that relies on it.
			sp.GetService<IErasureRetentionDeclarationLedger>(),

			// OPTIONAL, and WIRED HERE because an unwired optional dependency is the same thing as the
			// feature not existing. This is the sink the erasure writes its audit trail to, and that trail
			// is the audit-log half of the evidence an erasure verification reads back. A deployment that
			// registers no audit store hands null: it still destroys keys, writes the destruction ledger and
			// signs a certificate, and a verification reports the audit-log half as unestablished rather
			// than assuming it. Requiring one would refuse to start every deployment that performs erasures
			// without an audit log, which this extension does not register.
			sp.GetService<IAuditStore>(),
			sp.GetService<TimeProvider>()));

		services.TryAddScoped<IErasureService>(static sp => sp.GetRequiredService<ErasureService>());
		services.TryAddScoped<IErasureExecutor>(static sp => sp.GetRequiredService<ErasureService>());

		// The revisit for requests awaiting a provider's key destruction. Registered unconditionally so a host
		// with no background service (a serverless function, for example) can call it from its own trigger;
		// the optional erasure scheduler calls it too. The verification service is resolved optionally: without
		// one, waiting requests are reported and left waiting -- never completed unconfirmed.
		services.TryAddScoped<IErasureCompletionProcessor>(static sp => new ErasureCompletionProcessor(
			sp.GetRequiredService<ErasureService>(),
			sp.GetRequiredService<IErasureStore>(),
			sp.GetService<IErasureVerificationService>(),
			sp.GetRequiredService<ILogger<ErasureCompletionProcessor>>()));

		// The revisit for requests a legal hold deferred. Registered unconditionally for the same reason as
		// the pass above: a host with no background service calls it from its own trigger. Without it a
		// deferral is permanent -- nothing else re-examines the hold, so releasing or letting a hold lapse
		// would leave the request deferred forever with no signal, and the obligation to erase undischarged.
		services.TryAddScoped<IErasureHoldReevaluationProcessor>(static sp => new ErasureHoldReevaluationProcessor(
			sp.GetRequiredService<IErasureStore>(),
			sp.GetRequiredService<ILegalHoldService>(),
			sp.GetRequiredService<ILogger<ErasureHoldReevaluationProcessor>>(),
			sp.GetService<TimeProvider>()));

		// startup fail-fast: reject an erasure registration that has no data-inventory discovery
		// source AND no key-shred-only opt-in, so a completion certificate is never issued over unverified
		// coverage (marker-inseparable-from-wiring). Defense-in-depth with the runtime affirmative-coverage
		// gate in ErasureService.
		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IHostedService, ErasureDiscoverySourceValidator>());
		services.TryAddEnumerable(ServiceDescriptor.Singleton<IStartupPrerequisiteValidator, ErasureDiscoverySourceValidator>());

		// GDPR crypto-shred is a key-durability-REQUIRING composition: erasure works by destroying the
		// encryption key, so a volatile key provider makes the guarantee meaningless (the keys are gone on
		// restart regardless, and a "shred" over lost keys cannot be attested). Install the startup gate so
		// a volatile provider FAILS CLOSED unless the host opted in (AllowVolatileKeyProvider = true) — the
		// gate resolves the provider that actually won the TryAdd above (a registered durable provider wins).
		services.AddKeyDurabilityGate();
	}
}
