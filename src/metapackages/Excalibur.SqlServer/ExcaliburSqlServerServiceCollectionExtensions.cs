// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;

using Excalibur.SqlServer;

using Excalibur.Dispatch.Configuration;
using Excalibur.Dispatch.Middleware.Inbox;

using Microsoft.Extensions.Configuration;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Extension methods for registering the complete Excalibur SQL Server stack.
/// </summary>
public static class ExcaliburSqlServerServiceCollectionExtensions
{
	// The two sentences a caller needs: what makes this reflective, and what they can do about it.
	// Held as constants because the same requirement is stated on three members and a hand-copied
	// fourth is how the set comes to disagree with itself.
	private const string OutboxTrimRequirement =
		"The outbox registered by this stack serializes message payloads reflectively. Supply JsonSerializerOptions with a source-generated TypeInfoResolver for your message types to satisfy this under trimming.";

	private const string OutboxAotRequirement =
		"The outbox registered by this stack serializes message payloads reflectively, which requires dynamic code generation. There is no ahead-of-time-safe alternative entry point for this stack.";

	private const string BindingTrimRequirement =
		OutboxTrimRequirement + " Binding the configuration section also reflects over the options type.";

	private const string BindingAotRequirement =
		OutboxAotRequirement + " Binding the configuration section also requires dynamic code.";

	// Shown when this stack declared outbox delivery and no mechanism is registered. Names the option a
	// consumer would set, because the condition it describes is otherwise completely silent: staging
	// succeeds, every handler returns success, the rows are durable, and nothing is ever published.
	private const string OutboxDeliveryMissingMessage =
		"AddExcaliburSqlServer registers an outbox and this host is configured to deliver from it, but no "
		+ "delivery mechanism is registered, so staged messages would be written durably and never "
		+ "published. Nothing would report this: handlers return success and the rows simply accumulate. "
		+ "If this host is meant to stage only -- because another process drains the same table, or because "
		+ "it is a serverless or scheduled host that triggers IOutboxProcessor itself -- say so explicitly "
		+ "with ExcaliburSqlServerOptions.UseOutboxDelivery = false. Otherwise leave UseOutboxDelivery at "
		+ "its default of true and do not remove the outbox background service registration.";

	/// <summary>
	/// Adds the complete Excalibur SQL Server stack: event sourcing, outbox, inbox,
	/// sagas, leader election, audit logging, compliance, and data access.
	/// </summary>
	/// <param name="services">The service collection.</param>
	/// <param name="configure">An action to configure the SQL Server options.</param>
	/// <returns>The service collection for chaining.</returns>
	/// <exception cref="ArgumentNullException">Thrown when <paramref name="services"/> or <paramref name="configure"/> is <see langword="null"/>.</exception>
	/// <example>
	/// <code>
	/// services.AddExcaliburSqlServer(sql =>
	/// {
	///     sql.ConnectionString = connectionString;
	///     sql.UseLeaderElection = true;
	///     sql.ConfigureSaga(saga => saga.SchemaName("custom"));
	///     sql.ConfigureAuditLogging(audit => audit.SchemaName = "audit");
	/// });
	/// </code>
	/// </example>
	/// <remarks>
	/// <para>
	/// The outbox is registered <b>with delivery</b>: this host both stages messages and publishes them,
	/// through a background drain. A host that should stage only — because a different process drains the
	/// same table, or because it is a serverless or scheduled host that triggers <c>IOutboxProcessor</c>
	/// itself — declares that with <c>ExcaliburSqlServerOptions.UseOutboxDelivery = false</c>. It has to be
	/// declared rather than reached by omission: a host that stages with nothing to publish returns success
	/// from every handler and delivers nothing, so this stack refuses to start if it is configured to
	/// deliver and no mechanism is present. Both overloads of this method behave this way.
	/// </para>
	/// <para>
	/// Not usable under Native AOT: the outbox this stack registers serializes message payloads
	/// reflectively and there is no ahead-of-time-safe alternative entry point. Under trimming it is
	/// usable, but you must supply <c>JsonSerializerOptions</c> with a source-generated
	/// <c>TypeInfoResolver</c> covering your message types.
	/// </para>
	/// </remarks>
	[RequiresUnreferencedCode(OutboxTrimRequirement)]
	[RequiresDynamicCode(OutboxAotRequirement)]
	public static IServiceCollection AddExcaliburSqlServer(
		this IServiceCollection services,
		Action<ExcaliburSqlServerOptions> configure)
	{
		ArgumentNullException.ThrowIfNull(services);
		ArgumentNullException.ThrowIfNull(configure);

		var options = new ExcaliburSqlServerOptions();
		configure(options);

		return RegisterSqlServerServices(services, options);
	}

	/// <summary>
	/// Adds the complete Excalibur SQL Server stack using an <see cref="IConfiguration"/> section.
	/// </summary>
	/// <param name="services">The service collection.</param>
	/// <param name="configuration">The configuration section to bind options from.</param>
	/// <returns>The service collection for chaining.</returns>
	/// <exception cref="ArgumentNullException">Thrown when <paramref name="services"/> or <paramref name="configuration"/> is <see langword="null"/>.</exception>
	/// <remarks>
	/// <para>
	/// Registers the outbox <b>with delivery</b>, exactly as the <see cref="Action{T}"/> overload does, and
	/// refuses to start on the same condition. <c>UseOutboxDelivery</c> binds from the configuration
	/// section like every other member, so a stage-only host sets it to <c>false</c> there. This is stated
	/// for this overload rather than left to be assumed from the other one.
	/// </para>
	/// <para>
	/// Not usable under Native AOT: the outbox this stack registers serializes message payloads
	/// reflectively and there is no ahead-of-time-safe alternative entry point. Under trimming it is
	/// usable, but you must supply <c>JsonSerializerOptions</c> with a source-generated
	/// <c>TypeInfoResolver</c> covering your message types. Binding the section also reflects over the
	/// options type.
	/// </para>
	/// </remarks>
	[RequiresUnreferencedCode(BindingTrimRequirement)]
	[RequiresDynamicCode(BindingAotRequirement)]
	public static IServiceCollection AddExcaliburSqlServer(
		this IServiceCollection services,
		IConfiguration configuration)
	{
		ArgumentNullException.ThrowIfNull(services);
		ArgumentNullException.ThrowIfNull(configuration);

		var options = new ExcaliburSqlServerOptions();
		configuration.Bind(options);

		return RegisterSqlServerServices(services, options);
	}

	[RequiresUnreferencedCode(OutboxTrimRequirement)]
	[RequiresDynamicCode(OutboxAotRequirement)]
	private static IServiceCollection RegisterSqlServerServices(
		IServiceCollection services,
		ExcaliburSqlServerOptions options)
	{
		// Core: Dispatch + EventSourcing + Outbox (via the starter metapackage). That call stages outbox
		// messages durably and starts no delivery loop of its own, which is correct for the starter -- it
		// says so on its own surface. It is NOT correct here: this entry point advertises a complete stack
		// including the outbox, and an outbox nothing drains is not an outbox. Delivery is therefore
		// declared below rather than left for the consumer to discover.
		// UseInbox means the inbox is OPERATIVE, not that a store is in the container: the store is read by
		// the retry drain and the manual IInboxProcessor path, while DEDUPLICATION is performed by the inbox
		// middleware. Registering the store alone left a host that took the default with an option named
		// UseInbox set to true and nothing deduplicating, and no way to tell -- an absence of duplicate
		// suppression looks exactly like an absence of duplicates. So the option places both halves.
		var configureDispatch = options.DispatchConfiguration;
		if (options.UseInbox)
		{
			// Mirrors AddDispatchWithSqlServer's own default for a host that supplied no dispatch configuration.
			var handlers = configureDispatch ?? (static dispatch => _ = dispatch.AddHandlersFromEntryAssembly());
			configureDispatch = dispatch =>
			{
				// WithInboxMode selects the durable store-backed inbox over in-memory deduplication, which is
				// the correct mode here because a store is registered below. Pipeline position is decided by
				// the middleware's own declared stage, not by where it is added.
				_ = dispatch.WithInboxMode().UseInbox();
				handlers(dispatch);
			};
		}

		_ = services.AddDispatchWithSqlServer(options.ConnectionString, configureDispatch);

		// Outbox DELIVERY. The store is already registered by the call above; this is what publishes from
		// it. On by default because this entry point advertises a complete stack, and a preset that omits
		// the one component that makes an outbox an outbox is a broken promise rather than a smaller
		// feature set.
		//
		// The requirement is asserted from the SAME branch that does the wiring, deliberately: a marker a
		// host could carry without the mechanism it attests is the advertised-but-unwired defect wearing a
		// different hat, so the assertion and the registration are one act. If AddOutboxHostedService ever
		// stops registering a drain, this host stops starting instead of silently staging into a void.
		RegisterOutboxDelivery(services, options);

		// Inbox (builder API)
		if (options.UseInbox)
		{
			_ = services.AddExcaliburInbox(inbox =>
				inbox.UseSqlServer(sql =>
				{
					sql.ConnectionString(options.ConnectionString);
					options.InboxConfiguration?.Invoke(sql);
				}));
		}

		// Saga (builder API) — routed through IExcaliburBuilder bridge so the
		// flat aggregator stays internal composition-root policy.
		if (options.UseSaga)
		{
			_ = services.AddExcalibur(excalibur =>
				excalibur.AddSagas(saga =>
					saga.UseSqlServer(sql =>
					{
						sql.ConnectionString(options.ConnectionString);
						options.SagaConfiguration?.Invoke(sql);
					})));
		}

		// Leader Election (builder API) — routed through IExcaliburBuilder
		// bridge so the flat aggregator stays internal .
		if (options.UseLeaderElection)
		{
			_ = services.AddExcalibur(excalibur =>
				excalibur.AddLeaderElection(le =>
					le.UseSqlServer(sql =>
					{
						sql.ConnectionString(options.ConnectionString)
						   .LockResource("excalibur-leader");
						options.LeaderElectionConfiguration?.Invoke(sql);
					})));
		}

		// Audit Logging
		if (options.UseAuditLogging)
		{
			_ = services.AddSqlServerAuditStore(audit =>
			{
				audit.ConnectionString = options.ConnectionString;
				options.AuditLoggingConfiguration?.Invoke(audit);
			});
		}

		// Compliance (key escrow + erasure + legal hold + data inventory)
		//
		// The whole set, not escrow and erasure alone. Erasure consults legal holds through an OPTIONAL
		// dependency and skips the check when it is absent, so wiring erasure without holds produces a
		// pipeline that destroys data irreversibly and never consults the records that exist to stop it.
		// AddLegalHoldService supplies the service the erasure path actually asks for; the store alone does
		// not, and a store without it is the configuration most easily mistaken for protection.
		if (options.UseCompliance)
		{
			_ = services.AddSqlServerKeyEscrow(escrow =>
			{
				escrow.ConnectionString = options.ConnectionString;
				options.KeyEscrowConfiguration?.Invoke(escrow);
			});

			_ = services.AddSqlServerErasureStore(erasure =>
			{
				erasure.ConnectionString = options.ConnectionString;
				options.ErasureConfiguration?.Invoke(erasure);
			});

			_ = services.AddSqlServerLegalHoldStore(hold => hold.ConnectionString = options.ConnectionString);
			_ = services.AddSqlServerDataInventoryStore(inventory => inventory.ConnectionString = options.ConnectionString);
			_ = services.AddLegalHoldService();
		}


		// LAST, deliberately. Everything this preset declares is above; a declaration the consumer makes
		// through the framework's own seam therefore runs after it and wins, which is the same precedence a
		// separate later AddExcalibur call already had. See ConfigureExcalibur's remarks for what is only
		// reachable this way -- tenancy, CDC, jobs, the identity map, data processing, assembly scanning,
		// and configuration of the event sourcing and outbox registrations this entry point makes for you.
		if (options.ExcaliburConfiguration is not null)
		{
			_ = services.AddExcalibur(options.ExcaliburConfiguration);
		}

		// Data Access
		_ = services.AddSqlServerDataExecutors(() => new Data.SqlClient.SqlConnection(options.ConnectionString));

		return services;
	}

	// Its own method so the delivery declaration and the assertion that proves it stay one unit, and so the
	// aggregator above does not accumulate this file's coupling budget for two calls.
	private static void RegisterOutboxDelivery(IServiceCollection services, ExcaliburSqlServerOptions options)
	{
		if (!options.UseOutboxDelivery)
		{
			// Declared stage-only. Nothing is registered and nothing is required, so this host starts with
			// an outbox it does not drain -- which is correct, because the consumer said so.
			return;
		}

		// A dead-letter queue, registered in the SAME branch and not optionally. The framework's default
		// processor refuses to run without one, and it is right to: delivery that cannot dispose of a
		// message it will never send has nowhere to put a poison message, so the message would be retried
		// forever and hold up everything behind it. Turning delivery on without this produced a host that
		// refused to start -- loudly, which is correct, but the preset should not be shipping a default
		// that cannot start. The durable queue rather than the discarding one, because this entry point
		// advertises a complete stack and silently discarding a message it could not deliver would be the
		// same class of defect as never delivering it.
		_ = services.AddSqlServerDeadLetterQueue(dlq => dlq.ConnectionString = options.ConnectionString);

		_ = services.AddOutboxHostedService();
		_ = services.RequireOutboxDelivery(OutboxDeliveryMissingMessage);
	}
}
