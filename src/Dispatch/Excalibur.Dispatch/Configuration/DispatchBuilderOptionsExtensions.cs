// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using Excalibur.Dispatch.Options.Configuration;
using Excalibur.Dispatch.Configuration;
using Excalibur.Dispatch;
using Excalibur.Dispatch.Options;

namespace Microsoft.Extensions.DependencyInjection;
/// <summary>
/// Extension methods for configuring Dispatch options in a fluent manner.
/// </summary>
public static class DispatchBuilderOptionsExtensions
{
	/// <summary>
	/// Configures Dispatch options using a fluent syntax.
	/// </summary>
	/// <param name="builder"> The dispatch builder. </param>
	/// <param name="configure"> Configuration action for dispatch options. </param>
	/// <returns> The builder for fluent configuration. </returns>
	/// <example>
	/// <code>
	/// builder.WithOptions(o =&gt; {
	/// o.Inbox.Enabled = true;                    // false = light mode
	/// o.Consumer.Dedupe.Enabled = !o.Inbox.Enabled;
	/// o.Consumer.AckAfterHandle = true;
	/// o.Outbox.Enabled = true;
	/// });
	/// </code>
	/// </example>
	public static IDispatchBuilder WithOptions(this IDispatchBuilder builder, Action<DispatchOptions> configure)
	{
		ArgumentNullException.ThrowIfNull(builder);
		ArgumentNullException.ThrowIfNull(configure);

		return builder.ConfigureOptions(configure);
	}

	/// <summary>
	/// Configures inbox-specific options.
	/// </summary>
	/// <param name="builder"> The dispatch builder. </param>
	/// <param name="configure"> Configuration action for inbox options. </param>
	/// <returns> The builder for fluent configuration. </returns>
	public static IDispatchBuilder WithInbox(this IDispatchBuilder builder, Action<InboxConfigurationOptions> configure)
	{
		ArgumentNullException.ThrowIfNull(builder);
		ArgumentNullException.ThrowIfNull(configure);

		return builder.ConfigureOptions<DispatchOptions>(options => configure(options.Inbox));
	}

	/// <summary>
	/// Configures outbox-specific options.
	/// </summary>
	/// <param name="builder"> The dispatch builder. </param>
	/// <param name="configure"> Configuration action for outbox options. </param>
	/// <returns> The builder for fluent configuration. </returns>
	public static IDispatchBuilder WithOutbox(this IDispatchBuilder builder, Action<OutboxConfigurationOptions> configure)
	{
		ArgumentNullException.ThrowIfNull(builder);
		ArgumentNullException.ThrowIfNull(configure);

		return builder.ConfigureOptions<DispatchOptions>(options => configure(options.Outbox));
	}

	/// <summary>
	/// Configures consumer-specific options.
	/// </summary>
	/// <param name="builder"> The dispatch builder. </param>
	/// <param name="configure"> Configuration action for consumer options. </param>
	/// <returns> The builder for fluent configuration. </returns>
	public static IDispatchBuilder WithConsumer(this IDispatchBuilder builder, Action<ConsumerOptions> configure)
	{
		ArgumentNullException.ThrowIfNull(builder);
		ArgumentNullException.ThrowIfNull(configure);

		return builder.ConfigureOptions<DispatchOptions>(options => configure(options.Consumer));
	}

	/// <summary>
	/// Selects the store-backed inbox in place of in-memory deduplication.
	/// </summary>
	/// <remarks>
	/// The inbox store is a persistence concern owned by a separate package and is not registered here.
	/// Register one alongside this call; start-up fails with an actionable message if none is present,
	/// rather than running with deduplication silently absent.
	/// </remarks>
	/// <param name="builder"> The dispatch builder. </param>
	/// <param name="configure"> Optional additional inbox configuration. </param>
	/// <returns> The builder for fluent configuration. </returns>
	public static IDispatchBuilder WithInboxMode(this IDispatchBuilder builder, Action<InboxConfigurationOptions>? configure = null)
	{
		ArgumentNullException.ThrowIfNull(builder);

		return builder.WithOptions(options =>
		{
			options.Inbox.Enabled = true;
			options.Consumer.Dedupe.Enabled = false; // Disable deduplication when inbox is enabled
			configure?.Invoke(options.Inbox);
		});
	}

	/// <summary>
	/// Enables light mode with in-memory deduplication only.
	/// </summary>
	/// <param name="builder"> The dispatch builder. </param>
	/// <param name="configure"> Optional additional consumer configuration. </param>
	/// <returns> The builder for fluent configuration. </returns>
	public static IDispatchBuilder WithLightMode(this IDispatchBuilder builder, Action<ConsumerOptions>? configure = null)
	{
		ArgumentNullException.ThrowIfNull(builder);

		return builder
			.WithOptions(options =>
			{
				// Says WHICH mode, and it is now READ rather than merely written: the durable-inbox
				// start-up guard refuses an operative inbox with no store, which is correct for a host
				// that asked for durability and wrong for one that asked for this. Both intents were
				// expressed by Inbox.Enabled alone while this flag -- the one that distinguishes them --
				// was consulted by nothing in the framework.
				options.Consumer.Dedupe.Enabled = true;
				configure?.Invoke(options.Consumer);
			})

			// SEATS the stage, which is what this method was missing. The inbox stage is the only
			// middleware that deduplicates and it chooses in-memory versus store-backed purely by whether
			// an IInboxStore is registered, so light mode is "the stage, operative, with no store" -- it
			// is not a second mechanism. This used to set Inbox.Enabled = false instead and seat nothing,
			// which turned OFF the one component whose capability the method's name advertises: a host
			// that called it got no deduplication at all while its own configuration reported otherwise.
			//
			// Registering the middleware is not enough on its own and that is why setting the flag alone
			// did not fix this: AddDispatch already TryAdds InboxMiddleware and InMemoryDeduplicator, but
			// a registered middleware that no profile places in the pipeline never runs. UseInbox() is
			// the one call that declares the stage operative, registers its dependencies AND places it,
			// and its seating is idempotent, so a host that also calls UseInbox() itself is unaffected.
			.UseInbox();
	}

	/// <summary>
	/// Configures options for high-performance scenarios.
	/// </summary>
	/// <param name="builder"> The dispatch builder. </param>
	/// <param name="enableInbox"> Whether to enable full inbox mode for durability. </param>
	/// <returns> The builder for fluent configuration. </returns>
	public static IDispatchBuilder WithPerformanceOptimizations(this IDispatchBuilder builder, bool enableInbox = false)
	{
		ArgumentNullException.ThrowIfNull(builder);

		return builder.WithOptions(options =>
		{
			options.MaxConcurrency = Environment.ProcessorCount * 4;

			if (enableInbox)
			{
				options.Inbox.Enabled = true;
				options.Consumer.Dedupe.Enabled = false;
			}

			// The false branch deliberately touches NEITHER flag now. It used to set
			// Inbox.Enabled = false and Consumer.Dedupe.Enabled = true, and since enableInbox defaults to
			// false, a host that had configured deduplication and then asked for performance tuning had it
			// silently switched off -- the later WithOptions callback wins, so the order of two unrelated
			// calls decided whether duplicates were suppressed. The flag it set in exchange was read by
			// nothing. A concurrency knob must not decide the delivery guarantee; the host states that with
			// WithLightMode, WithInbox or WithInboxMode.

			options.Consumer.MaxConcurrentMessages = Environment.ProcessorCount * 2;
		});
	}
}
