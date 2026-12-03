// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Excalibur.Cdc;
using Excalibur.Cdc.Firestore;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Extension methods for configuring Firestore CDC provider on <see cref="ICdcBuilder"/>.
/// </summary>
/// <remarks>
/// <para>
/// These extensions provide fluent provider selection by adding
/// provider-specific configuration to the core <see cref="ICdcBuilder"/> interface.
/// </para>
/// </remarks>
public static class CdcBuilderFirestoreExtensions
{
	/// <summary>
	/// Configures the CDC processor to use Google Cloud Firestore.
	/// </summary>
	/// <param name="builder">The CDC builder.</param>
	/// <param name="configure">Action to configure Firestore CDC options.</param>
	/// <returns>The builder for fluent chaining.</returns>
	/// <exception cref="ArgumentNullException">
	/// Thrown when <paramref name="builder"/> or <paramref name="configure"/> is null.
	/// </exception>
	/// <remarks>
	/// <para>
	/// Requires <see cref="Google.Cloud.Firestore.FirestoreDb"/> to be registered in the service collection.
	/// </para>
	/// </remarks>
	/// <example>
	/// <code>
	/// services.AddCdcProcessor(cdc =&gt;
	/// {
	///     cdc.UseFirestore(options =&gt;
	///     {
	///         options.ProjectId = "my-project";
	///         options.CollectionPath = "orders";
	///     })
	///     .EnableBackgroundProcessing();
	/// });
	/// </code>
	/// </example>
	public static ICdcBuilder UseFirestore(
		this ICdcBuilder builder,
		Action<FirestoreCdcOptions> configure)
	{
		ArgumentNullException.ThrowIfNull(builder);
		ArgumentNullException.ThrowIfNull(configure);

		_ = builder.Services.AddFirestoreCdc(configure);

		return builder;
	}

	/// <summary>
	/// Configures the CDC processor to use Google Cloud Firestore with a state store.
	/// </summary>
	/// <param name="builder">The CDC builder.</param>
	/// <param name="configureCdc">Action to configure Firestore CDC options.</param>
	/// <param name="configureStateStore">Action to configure Firestore CDC state store options.</param>
	/// <returns>The builder for fluent chaining.</returns>
	/// <exception cref="ArgumentNullException">
	/// Thrown when <paramref name="builder"/> or <paramref name="configureCdc"/> is null.
	/// </exception>
	/// <example>
	/// <code>
	/// services.AddCdcProcessor(cdc =&gt;
	/// {
	///     cdc.UseFirestore(
	///         cdc =&gt;
	///         {
	///             cdc.ProjectId = "my-project";
	///             cdc.CollectionPath = "orders";
	///         },
	///         state =&gt;
	///         {
	///             state.CollectionName = "cdc-positions";
	///         });
	/// });
	/// </code>
	/// </example>
	public static ICdcBuilder UseFirestore(
		this ICdcBuilder builder,
		Action<FirestoreCdcOptions> configureCdc,
		Action<FirestoreCdcStateStoreOptions> configureStateStore)
	{
		ArgumentNullException.ThrowIfNull(builder);
		ArgumentNullException.ThrowIfNull(configureCdc);
		ArgumentNullException.ThrowIfNull(configureStateStore);

		_ = builder.Services.AddFirestoreCdc(configureCdc);
		_ = builder.Services.AddFirestoreCdcStateStore(configureStateStore);

		return builder;
	}

	/// <summary>
	/// Configures the CDC processor to use Google Cloud Firestore with fluent builder configuration.
	/// </summary>
	/// <param name="builder">The CDC builder.</param>
	/// <param name="configure">Action to configure Firestore CDC settings via the fluent builder.</param>
	/// <returns>The builder for fluent chaining.</returns>
	/// <exception cref="ArgumentNullException">
	/// Thrown when <paramref name="builder"/> or <paramref name="configure"/> is null.
	/// </exception>
	/// <remarks>
	/// <para>
	/// This overload provides the fluent builder pattern with
	/// <see cref="IFirestoreCdcBuilder.WithStateStore(Action{ICdcStateStoreBuilder})"/>
	/// support for configuring a separate Firestore project for state persistence.
	/// Firestore uses project IDs instead of connection strings;
	/// use <c>ConnectionString</c> to set the project ID.
	/// </para>
	/// </remarks>
	/// <example>
	/// <code>
	/// services.AddCdcProcessor(cdc =&gt;
	/// {
	///     cdc.UseFirestore(firestore =&gt;
	///     {
	///         firestore.CollectionPath("orders")
	///                  .ProcessorName("order-cdc")
	///                  .MaxBatchSize(200)
	///                  .WithStateStore(state =&gt;
	///                  {
	///                      state.ConnectionString("my-state-project") // maps to project ID
	///                           .TableName("cdc-positions");           // maps to CollectionName
	///                  });
	///     });
	/// });
	/// </code>
	/// </example>
	[UnconditionalSuppressMessage("AOT", "IL2026:RequiresUnreferencedCode",
		Justification = "Options validation/binding uses reflection by design. AOT consumers should use source-generated alternatives.")]
	[UnconditionalSuppressMessage("AOT", "IL3050:RequiresDynamicCode",
		Justification = "Configuration binding uses reflection by design. AOT consumers should use source-generated alternatives.")]
	public static ICdcBuilder UseFirestore(
		this ICdcBuilder builder,
		Action<IFirestoreCdcBuilder> configure)
	{
		ArgumentNullException.ThrowIfNull(builder);
		ArgumentNullException.ThrowIfNull(configure);

		// Create and configure Firestore options
		var firestoreOptions = new FirestoreCdcOptions();
		var firestoreBuilder = new FirestoreCdcBuilder(firestoreOptions);
		configure(firestoreBuilder);

		// Register source CDC options
		_ = builder.Services.AddFirestoreCdc(opt =>
		{
			opt.CollectionPath = firestoreOptions.CollectionPath;
			opt.ProcessorName = firestoreOptions.ProcessorName;
			opt.MaxBatchSize = firestoreOptions.MaxBatchSize;
			opt.PollInterval = firestoreOptions.PollInterval;
		});

		// Register source BindConfiguration if set
		if (firestoreBuilder.SourceBindConfigurationPath is not null)
		{
			builder.Services.AddOptions<FirestoreCdcOptions>()
				.BindConfiguration(firestoreBuilder.SourceBindConfigurationPath)
				.ValidateOnStart();
		}

		// Register FirestoreDb based on builder connection values
		RegisterFirestoreClient(builder.Services, firestoreBuilder);

		// Configure state store if WithStateStore was called
		if (firestoreBuilder.StateStoreConfigure is not null)
		{
			var stateStoreOptions = new FirestoreCdcStateStoreOptions();
			var stateBuilder = new FirestoreCdcStateStoreBuilder(stateStoreOptions);
			firestoreBuilder.StateStoreConfigure(stateBuilder);

			_ = builder.Services.AddFirestoreCdcStateStore(opt =>
			{
				opt.CollectionName = stateStoreOptions.CollectionName;
			});

			// Register state store BindConfiguration if set
			if (stateBuilder.BindConfigurationPath is not null)
			{
				builder.Services.AddOptions<FirestoreCdcStateStoreOptions>()
					.BindConfiguration(stateBuilder.BindConfigurationPath)
					.ValidateOnStart();
			}
		}

		return builder;
	}

	private static void RegisterFirestoreClient(
		Microsoft.Extensions.DependencyInjection.IServiceCollection services,
		FirestoreCdcBuilder firestoreBuilder)
	{
		if (firestoreBuilder.ClientInstance is not null)
		{
			var client = firestoreBuilder.ClientInstance;
			services.TryAddSingleton(client);
		}
		else if (firestoreBuilder.ClientFactoryFunc is not null)
		{
			var factory = firestoreBuilder.ClientFactoryFunc;
			services.TryAddSingleton(factory);
		}
		else if (firestoreBuilder.EmulatorHostValue is not null)
		{
			var emulatorHost = firestoreBuilder.EmulatorHostValue;
			var projectId = firestoreBuilder.ProjectIdValue ?? "test-project";
			services.TryAddSingleton(_ =>

				// Endpoint and EmulatorDetection.EmulatorOnly are mutually exclusive: setting both
				// throws "Endpoint is set, contrary to use of EmulatorDetection.EmulatorOnly". An
				// explicit endpoint with insecure credentials reaches the emulator per-instance,
				// without the process-wide FIRESTORE_EMULATOR_HOST variable that is first-write-wins --
				// a second feature configured for a different emulator silently talks to the first
				// one's, and keeps doing so after that endpoint is gone.
				new Google.Cloud.Firestore.FirestoreDbBuilder
				{
					ProjectId = projectId,
					Endpoint = emulatorHost,
					ChannelCredentials = Grpc.Core.ChannelCredentials.Insecure,
				}.Build());
		}
		else if (firestoreBuilder.ProjectIdValue is not null)
		{
			var projectId = firestoreBuilder.ProjectIdValue;
			var credPath = firestoreBuilder.CredentialsPathValue;
			var credJson = firestoreBuilder.CredentialsJsonValue;

			services.TryAddSingleton(_ =>
			{
				var dbBuilder = new Google.Cloud.Firestore.FirestoreDbBuilder { ProjectId = projectId };
				if (credJson is not null)
				{
					dbBuilder.JsonCredentials = credJson;
				}
				else if (credPath is not null)
				{
					dbBuilder.CredentialsPath = credPath;
				}

				return dbBuilder.Build();
			});
		}
		// If no connection values set, FirestoreDb must already be registered in DI
	}
}
