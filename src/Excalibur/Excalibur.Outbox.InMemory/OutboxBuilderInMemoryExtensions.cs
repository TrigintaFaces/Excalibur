// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Outbox;
using Excalibur.Outbox.InMemory;

using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Extension methods for configuring in-memory provider on <see cref="IOutboxBuilder"/>.
/// </summary>
/// <remarks>
/// <para>
/// These extensions provide fluent provider selection by adding
/// provider-specific configuration to the core <see cref="IOutboxBuilder"/> interface.
/// </para>
/// <para>
/// The in-memory provider is intended for testing and development scenarios only.
/// Data is not persisted and is lost when the application restarts.
/// </para>
/// </remarks>
public static class OutboxBuilderInMemoryExtensions
{
	/// <summary>
	/// Configures the outbox to use in-memory storage.
	/// </summary>
	/// <param name="builder">The outbox builder.</param>
	/// <param name="configure">Optional action to configure in-memory-specific options.</param>
	/// <returns>The builder for fluent chaining.</returns>
	/// <exception cref="ArgumentNullException">
	/// Thrown when <paramref name="builder"/> is null.
	/// </exception>
	/// <remarks>
	/// <para>
	/// This is the primary method for configuring in-memory as the outbox storage provider.
	/// It registers the <see cref="InMemoryOutboxStore"/> and related services.
	/// </para>
	/// <para>
	/// <strong>Warning:</strong> The in-memory store is not suitable for production use.
	/// Use it only for unit tests, integration tests, or local development.
	/// </para>
	/// </remarks>
	/// <example>
	/// <code>
	/// // Simple test configuration
	/// services.AddExcalibur(x => x.AddOutbox(outbox =>
	/// {
	///     outbox.UseInMemory()
	///           .WithProcessing(p => p.BatchSize(10));
	/// }));
	///
	/// // With custom limits
	/// services.AddExcalibur(x => x.AddOutbox(outbox =>
	/// {
	///     outbox.UseInMemory(inmemory =>
	///     {
	///         inmemory.MaxMessages(100)
	///                 .RetentionPeriod(TimeSpan.FromMinutes(5));
	///     });
	/// }));
	/// </code>
	/// </example>
	public static IOutboxBuilder UseInMemory(
		this IOutboxBuilder builder,
		Action<IInMemoryOutboxBuilder>? configure = null)
	{
		ArgumentNullException.ThrowIfNull(builder);

		// Create and configure in-memory options
		var inmemoryOptions = new InMemoryOutboxOptions();

		if (configure is not null)
		{
			var inmemoryBuilder = new InMemoryOutboxBuilder(inmemoryOptions);
			configure(inmemoryBuilder);
		}

		// Register in-memory options
		_ = builder.Services.AddOptions<InMemoryOutboxOptions>()
			.Configure(opt =>
			{
				opt.MaxMessages = inmemoryOptions.MaxMessages;
				opt.DefaultRetentionPeriod = inmemoryOptions.DefaultRetentionPeriod;
			})
			.ValidateOnStart();

		builder.Services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IValidateOptions<InMemoryOutboxOptions>, InMemoryOutboxOptionsValidator>());

		// Register in-memory outbox store
		// The store's constructor is internal (it is not part of the consumer contract), and
		// ActivatorUtilities only considers public constructors -- so the type must be created by an
		// explicit factory here rather than by TryAddSingleton<T>()'s implementation-type activation.
		// AddTenantAwareStore emits the ITenantPartitionedCapability<IOutboxStore> marker inseparably from
		// the store registration: InMemoryOutboxStore implements ITenantPartitionedStore because it persists
		// TenantId on every message and hands it back on drain rather than reading an ambient ITenantContext.
		builder.Services.AddTenantAwareStore<IOutboxStore, InMemoryOutboxStore>(static sp => new InMemoryOutboxStore(
			sp.GetRequiredService<IOptions<InMemoryOutboxOptions>>(),
			sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<InMemoryOutboxStore>>(),
            sp.GetService<TimeProvider>() ?? TimeProvider.System,
			sp.GetService<Excalibur.Outbox.OutboxMetadataSerialization>()
				?? Excalibur.Outbox.DefaultOutboxHeaderMetadata.Serialization));
		builder.Services.AddKeyedSingleton<IOutboxStore>("inmemory", (sp, _) => sp.GetRequiredService<InMemoryOutboxStore>());
		builder.Services.TryAddKeyedSingleton<IOutboxStore>("default", (sp, _) =>
			sp.GetRequiredKeyedService<IOutboxStore>("inmemory"));

		return builder;
	}
}
