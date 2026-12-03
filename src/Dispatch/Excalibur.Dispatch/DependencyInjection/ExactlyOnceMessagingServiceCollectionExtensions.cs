// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using System.Diagnostics.CodeAnalysis;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Options.Delivery;

using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Extension methods for registering turnkey exactly-once messaging — the composed outbox, inbox, and
/// deduplication primitives behind a single call with a documented delivery-guarantee boundary.
/// </summary>
public static class ExactlyOnceMessagingServiceCollectionExtensions
{
	/// <summary>
	/// Registers turnkey exactly-once messaging by composing the outbox store, the inbox store, and the
	/// deduplication window into one registration with a documented delivery-guarantee boundary (see
	/// <see cref="ExactlyOnceOptions"/>).
	/// </summary>
	/// <remarks>
	/// <para>
	/// Use this overload when both store types have a public constructor and nothing else registers them: the
	/// container constructs them. For a store its provider registers (every store whose constructors are not
	/// public), register the stores with the provider and call
	/// <see cref="AddExactlyOnceMessaging(IServiceCollection, Action{ExactlyOnceOptions}?)"/> instead.
	/// </para>
	/// <para>
	/// This composes the existing <see cref="DeliveryServiceCollectionExtensions.AddOutbox{TStore}"/> and
	/// <see cref="DeliveryServiceCollectionExtensions.AddInbox{TStore}"/> registrations (inheriting their
	/// startup capability guards).
	/// </para>
	/// <para>
	/// <b>Guarantee boundary:</b> exactly-once when the inbox store implements
	/// <see cref="ITransactionalInboxStore"/>; otherwise at-least-once with durable deduplication (handlers must
	/// be idempotent). Set <see cref="ExactlyOnceOptions.RequireTransactionalExactlyOnce"/> to fail fast at
	/// startup unless the transactional guarantee is available.
	/// </para>
	/// </remarks>
	/// <typeparam name="TOutboxStore">The outbox store implementation type.</typeparam>
	/// <typeparam name="TInboxStore">The inbox store implementation type.</typeparam>
	/// <param name="services">The service collection to register into.</param>
	/// <param name="configure">An optional delegate to configure <see cref="ExactlyOnceOptions"/>.</param>
	/// <returns>The same <see cref="IServiceCollection"/> for chaining.</returns>
	public static IServiceCollection AddExactlyOnceMessaging<
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TOutboxStore,
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TInboxStore>(
		this IServiceCollection services,
		Action<ExactlyOnceOptions>? configure = null)
		where TOutboxStore : class, IOutboxStore
		where TInboxStore : class, IInboxStore
	{
		ArgumentNullException.ThrowIfNull(services);

		// Compose the hardened outbox + inbox registrations (each brings its own ValidateOnStart capability guards).
		_ = services.AddOutbox<TOutboxStore>();
		_ = services.AddInbox<TInboxStore>();

		return AddExactlyOnceCore(services, configure);
	}

	/// <summary>
	/// Registers turnkey exactly-once messaging over an outbox store and an inbox store that their providers
	/// registered.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Use this overload when the stores are registered by their provider's own method, for example
	/// <c>AddSqlServerOutboxStore(...)</c> and <c>AddSqlServerInboxStore(...)</c>. That is the only way to
	/// register a store whose constructors are not public, which includes the SQL Server and Postgres outbox stores.
	/// Use <see cref="AddExactlyOnceMessaging{TOutboxStore, TInboxStore}"/> when both store types have a public
	/// constructor and nothing else registers them.
	/// </para>
	/// <para>
	/// This overload registers no store. It applies the same delivery defaults, start-up capability guards and
	/// guarantee boundary as the generic overload, and the provider registrations may come before or after it.
	/// The host refuses to start, naming the missing store, when no outbox store or no inbox store is registered
	/// under the <c>"default"</c> key.
	/// </para>
	/// <para>
	/// <b>Guarantee boundary:</b> exactly-once when the inbox store offers a transactional seam; otherwise
	/// at-least-once with durable deduplication (handlers must be idempotent). Set
	/// <see cref="ExactlyOnceOptions.RequireTransactionalExactlyOnce"/> to fail fast at startup unless the
	/// transactional guarantee is available.
	/// </para>
	/// </remarks>
	/// <param name="services">The service collection to register into.</param>
	/// <param name="configure">An optional delegate to configure <see cref="ExactlyOnceOptions"/>.</param>
	/// <returns>The same <see cref="IServiceCollection"/> for chaining.</returns>
	public static IServiceCollection AddExactlyOnceMessaging(
		this IServiceCollection services,
		Action<ExactlyOnceOptions>? configure = null)
	{
		ArgumentNullException.ThrowIfNull(services);

		_ = services.AddOutboxDelivery(configure: null);
		_ = services.AddInboxDelivery(configure: null);

		return AddExactlyOnceCore(services, configure);
	}

	private static IServiceCollection AddExactlyOnceCore(IServiceCollection services, Action<ExactlyOnceOptions>? configure)
	{
		var builder = services.AddOptions<ExactlyOnceOptions>();
		if (configure is not null)
		{
			_ = builder.Configure(configure);
		}

		// The capability guard below is what there is to validate; it runs when the host starts.
		_ = builder.ValidateOnStart();

		// Structural guarantee-boundary guard: an explicit transactional-exactly-once request fails fast at
		// startup unless the inbox store can honor it, rather than silently degrading to at-least-once.
		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IValidateOptions<ExactlyOnceOptions>, TransactionalExactlyOnceCapabilityValidator>());

		return services;
	}
}
