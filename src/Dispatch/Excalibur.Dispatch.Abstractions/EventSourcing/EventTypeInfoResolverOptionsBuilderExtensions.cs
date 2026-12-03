// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

using Excalibur.Dispatch;

using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Lets an event store's options take the application's registered source-generated event metadata, and
/// checks at startup that the store has metadata it can serialize with.
/// </summary>
public static class EventTypeInfoResolverOptionsBuilderExtensions
{
	/// <summary>
	/// Defaults the store's type-info resolver to the one registered by <c>AddAotEventSerializer</c>, and
	/// fails startup when the store has no resolver and reflection-based serialization is unavailable.
	/// </summary>
	/// <typeparam name="TOptions">The event store's options type.</typeparam>
	/// <param name="builder">The options builder for the store's options.</param>
	/// <param name="getResolver">Reads the store's configured resolver.</param>
	/// <param name="setResolver">Sets the store's resolver.</param>
	/// <returns>The same <paramref name="builder"/> for chaining.</returns>
	/// <remarks>
	/// A resolver the host configured explicitly is kept. The startup check runs where the options are
	/// validated on start, which every shipped event store registration does.
	/// </remarks>
	/// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
	public static OptionsBuilder<TOptions> UseRegisteredEventTypeInfoResolver<TOptions>(
		this OptionsBuilder<TOptions> builder,
		Func<TOptions, IJsonTypeInfoResolver?> getResolver,
		Action<TOptions, IJsonTypeInfoResolver> setResolver)
		where TOptions : class
	{
		ArgumentNullException.ThrowIfNull(builder);
		ArgumentNullException.ThrowIfNull(getResolver);
		ArgumentNullException.ThrowIfNull(setResolver);

		_ = builder.PostConfigure<IServiceProvider>((options, serviceProvider) =>
		{
			if (getResolver(options) is null
				&& serviceProvider.GetKeyedService<IJsonTypeInfoResolver>(EventSerializationDefaults.TypeInfoResolverServiceKey)
					is { } registered)
			{
				setResolver(options, registered);
			}
		});

		return builder.Validate(
			options => EventSerializationDefaults.HasUsableTypeInfoResolver(
				getResolver(options), JsonSerializer.IsReflectionEnabledByDefault),
			$"{typeof(TOptions).Name} has no event type-info resolver and reflection-based serialization is " +
			"unavailable (Native AOT, or the System.Text.Json.JsonSerializer.IsReflectionEnabledByDefault " +
			"switch is off), so this event store could not serialize an event. Register your source-generated " +
			"JsonSerializerContext with AddAotEventSerializer(context) or dispatch.UseSourceGeneration(context), " +
			"or set the store's EventTypeInfoResolver option.");
	}
}
