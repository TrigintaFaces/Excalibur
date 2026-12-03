// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

using Excalibur.EventSourcing;
using Excalibur.EventSourcing.DependencyInjection;
using Excalibur.EventSourcing.Gcs;
using Excalibur.EventSourcing.Gcs.DependencyInjection;

using Google.Apis.Auth.OAuth2;
using Google.Cloud.Storage.V1;

using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Extension methods for registering the GCS cold event store.
/// </summary>
public static class GcsColdEventStoreExtensions
{
	/// <summary>
	/// Registers the Google Cloud Storage cold event store provider using a fluent builder.
	/// </summary>
	/// <param name="builder">The event sourcing builder.</param>
	/// <param name="configure">Configuration action for the GCS builder.</param>
	/// <returns>The builder for fluent chaining.</returns>
	/// <example>
	/// <code>
	/// services.AddExcalibur(x => x.AddEventSourcing(es =&gt;
	/// {
	///     es.UseTieredStorage(policy =&gt; policy.MaxAge = TimeSpan.FromDays(90));
	///     es.UseGcsColdEventStore(gcs =&gt;
	///     {
	///         gcs.ProjectId("my-project")
	///            .BucketName("my-cold-events");
	///     });
	/// }));
	/// </code>
	/// </example>
	/// <remarks>
	/// This provider is not supported in a Native AOT application. The Google Cloud Storage client library
	/// builds every request by reflecting over the request object, so a native executable sends requests with
	/// their parameters missing. The two attributes below report that when the application is built, and on a
	/// host without dynamic code this method throws rather than registering a store that fails on first use.
	/// The Amazon S3 and Azure Blob cold event stores are the providers to use in a Native AOT application.
	/// </remarks>
	/// <exception cref="PlatformNotSupportedException">The application is running without dynamic code (Native AOT).</exception>
	[RequiresUnreferencedCode(GcsAheadOfTimeSupport.Message)]
	[RequiresDynamicCode(GcsAheadOfTimeSupport.Message)]
	public static IEventSourcingBuilder UseGcsColdEventStore(
		this IEventSourcingBuilder builder,
		Action<IEventSourcingGcsBuilder> configure)
	{
		ArgumentNullException.ThrowIfNull(builder);
		ArgumentNullException.ThrowIfNull(configure);
		GcsAheadOfTimeSupport.ThrowIfUnsupported(RuntimeFeature.IsDynamicCodeSupported);

		var gcsBuilder = new EventSourcingGcsBuilder();
		configure(gcsBuilder);

		RegisterOptionsAndServices(builder, gcsBuilder);

		return builder;
	}

	[RequiresUnreferencedCode(GcsAheadOfTimeSupport.Message)]
	[RequiresDynamicCode(GcsAheadOfTimeSupport.Message)]
	private static void RegisterOptionsAndServices(
		IEventSourcingBuilder builder,
		EventSourcingGcsBuilder gcsBuilder)
	{
		// Configure options from builder state
		_ = builder.Services.Configure<GcsColdEventStoreOptions>(opt =>
		{
			if (gcsBuilder.LayoutValue.HasValue)
			{
				opt.Layout = gcsBuilder.LayoutValue.Value;
			}

			if (gcsBuilder.BucketNameValue is not null)
			{
				opt.BucketName = gcsBuilder.BucketNameValue;
			}

			if (gcsBuilder.ObjectPrefixValue is not null)
			{
				opt.ObjectPrefix = gcsBuilder.ObjectPrefixValue;
			}
		});

		// Register BindConfiguration if set
		if (gcsBuilder.BindConfigurationPath is not null)
		{
			builder.Services.AddOptions<GcsColdEventStoreOptions>()
				.BindConfiguration(gcsBuilder.BindConfigurationPath)
				.ValidateOnStart();
		}

		builder.Services.AddOptionsWithValidateOnStart<GcsColdEventStoreOptions>();
		builder.Services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IValidateOptions<GcsColdEventStoreOptions>, GcsColdEventStoreOptionsValidator>());

		// Register StorageClient based on connection path
		var hasBuilderClient = gcsBuilder.ClientInstance is not null
			|| gcsBuilder.ClientFactoryFunc is not null;

		if (hasBuilderClient)
		{
			RegisterBuilderManagedClient(builder.Services, gcsBuilder);
		}

		// Register cold event store
		builder.Services.TryAddSingleton<IColdEventStore>(sp =>
		{
			var options = sp.GetRequiredService<IOptions<GcsColdEventStoreOptions>>().Value;

			// Resolve or create StorageClient
			var storageClient = sp.GetService<StorageClient>();
			var ownsClient = storageClient is null;
			if (storageClient is null)
			{
				GoogleCredential? credential = null;
				if (gcsBuilder.CredentialsPathValue is not null)
				{
					credential = GoogleCredential.FromFile(gcsBuilder.CredentialsPathValue);
				}
				else if (gcsBuilder.CredentialsJsonValue is not null)
				{
					credential = GoogleCredential.FromJson(gcsBuilder.CredentialsJsonValue);
				}

				storageClient = new GcsRawStorageClientBuilder
				{
					Credential = credential?.CreateScoped(Google.Apis.Storage.v1.StorageService.Scope.DevstorageFullControl),
				}.Build();
			}

			try
			{
				return new GcsColdEventStore(
					storageClient,
					options.BucketName!,
					options.ObjectPrefix,
					sp.GetRequiredService<ILogger<GcsColdEventStore>>(),
					options.Layout,
					ownsClient);
			}
			catch
			{
				if (ownsClient)
				{
					storageClient.Dispose();
				}

				throw;
			}
		});
	}

	private static void RegisterBuilderManagedClient(
		IServiceCollection services,
		EventSourcingGcsBuilder gcsBuilder)
	{
		if (gcsBuilder.ClientInstance is not null)
		{
			var client = gcsBuilder.ClientInstance;
			services.TryAddSingleton(client);
		}
		else if (gcsBuilder.ClientFactoryFunc is not null)
		{
			var factory = gcsBuilder.ClientFactoryFunc;
			services.TryAddSingleton(factory);
		}
	}
}
