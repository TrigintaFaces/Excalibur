// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Excalibur.Dispatch;

/// <summary>
/// Provides the single canonical <see cref="JsonSerializerOptions"/> contract used to serialize and
/// deserialize event payloads across every event store and the default event serializer.
/// </summary>
/// <remarks>
/// Event stores historically declared their own inline options that diverged from the read path: some
/// omitted the string-enum converter (writing an enum as a number) or the null-ignore condition, so an
/// event written by a store could mis-read when loaded through the serializer. Sourcing one options
/// instance here keeps write and read byte-for-byte compatible on enum and nullable-property handling.
/// </remarks>
public static class EventSerializationDefaults
{
	/// <summary>
	/// Creates a new <see cref="JsonSerializerOptions"/> configured with the canonical event contract:
	/// camelCase property names, enums written as strings, and null values omitted.
	/// </summary>
	/// <remarks>
	/// A fresh instance is returned per call because <see cref="JsonSerializerOptions"/> becomes read-only
	/// once used; callers that need to cache it should hold the returned instance for their own lifetime.
	/// </remarks>
	/// <returns>The canonical serializer options for event payloads and metadata.</returns>
	[UnconditionalSuppressMessage("AOT", "IL3050:RequiresDynamicCode",
		Justification = "The non-generic string-enum converter is the reflection-based event serialization path; the AOT opt-in is enforced where the reflection serializer is constructed.")]
	public static JsonSerializerOptions CreateCanonicalOptions()
	{
		var options = CreateCanonicalOptionsForSourceGeneration();
		options.Converters.Add(new JsonStringEnumConverter());
		return options;
	}

	// Generated enum metadata supplies the string representation. Do not instantiate the dynamic
	// nongeneric enum converter on this path, or attach a reflection resolver here.
	internal static JsonSerializerOptions CreateCanonicalOptionsForSourceGeneration() => new()
	{
		PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
		DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
	};

	/// <summary>
	/// Gets the single frozen (read-only) canonical <see cref="JsonSerializerOptions"/> instance shared by
	/// every event store and the default event serializer.
	/// </summary>
	/// <remarks>
	/// This instance is <see cref="JsonSerializerOptions.IsReadOnly"/> and therefore safe to share without
	/// defensive copying; it must not be mutated. Callers that need a mutable copy call
	/// <see cref="CreateCanonicalOptions"/>. Prefer reading it through the <c>JsonSerializerOptions.Events</c>
	/// extension accessor at adoption sites.
	/// </remarks>
	/// <value>The frozen canonical serializer options for event payloads and metadata.</value>
	public static JsonSerializerOptions Canonical => LegacyCanonicalHolder.Value;

	/// <summary>
	/// The service key under which the application's source-generated event type-info resolver is registered.
	/// </summary>
	/// <remarks>
	/// <c>AddAotEventSerializer</c> registers its <see cref="JsonSerializerContext"/> under this key, and an
	/// event store whose own resolver option is unset serializes through it.
	/// </remarks>
	public const string TypeInfoResolverServiceKey = "Excalibur.Dispatch.EventTypeInfoResolver";

	// Without a resolver a store falls back to reflection, which works only where reflection is enabled.
	internal static bool HasUsableTypeInfoResolver(
		System.Text.Json.Serialization.Metadata.IJsonTypeInfoResolver? resolver,
		bool reflectionEnabled) => resolver is not null || reflectionEnabled;


	/// <summary>
	/// Attaches a host-supplied source-generated type-info resolver to canonical event serializer options
	/// and freezes them.
	/// </summary>
	/// <remarks>
	/// The resolver supplies type METADATA only. It is attached to the canonical options rather than
	/// replacing them, so the naming policy, string-enum representation and null handling that fix the
	/// stored wire format stay canonical and apply to whichever resolver is in use -- events written with a
	/// resolver are byte-identical to events written without one.
	/// <para>
	/// Supplying no resolver is only viable where reflection-based serialization is available. Where it is
	/// not -- a Native AOT publish, or any host that has disabled the
	/// <c>System.Text.Json.JsonSerializer.IsReflectionEnabledByDefault</c> feature switch -- an absent
	/// resolver is rejected here, at store construction, rather than surfacing as a failure on the first
	/// event a running application tries to write.
	/// </para>
	/// </remarks>
	/// <param name="jsonOptions">The canonical serializer options to attach the resolver to.</param>
	/// <param name="resolver">The host's resolver, or <see langword="null"/> to keep the reflection path.</param>
	/// <returns><see langword="true"/> when a resolver was attached.</returns>
	/// <exception cref="InvalidOperationException">
	/// <paramref name="resolver"/> is <see langword="null"/> and reflection-based serialization is
	/// unavailable, so the reflection path this would fall back to cannot run.
	/// </exception>
	public static bool TryApplyTypeInfoResolver(
		JsonSerializerOptions jsonOptions,
		System.Text.Json.Serialization.Metadata.IJsonTypeInfoResolver? resolver)
		=> TryApplyTypeInfoResolver(jsonOptions, resolver, JsonSerializer.IsReflectionEnabledByDefault);

	// The reflection-availability flag is a parameter rather than a direct read of
	// JsonSerializer.IsReflectionEnabledByDefault so the AOT arm is reachable from a test: the switch is
	// read once per process by System.Text.Json and cannot be flipped from inside a running test host.
	internal static bool TryApplyTypeInfoResolver(
		JsonSerializerOptions jsonOptions,
		System.Text.Json.Serialization.Metadata.IJsonTypeInfoResolver? resolver,
		bool reflectionEnabled)
	{
		ArgumentNullException.ThrowIfNull(jsonOptions);

		if (resolver is null)
		{
			// No resolver means the reflection path. Under Native AOT that path cannot run at all, and the
			// only signal a consumer would otherwise get is a NotSupportedException from the first event
			// they serialize -- in production, on a store that constructed cleanly. Name the requirement
			// and the property that satisfies it instead.
			if (!reflectionEnabled)
			{
				throw new InvalidOperationException(
					"Reflection-based serialization is unavailable in this application (Native AOT, or " +
					"the System.Text.Json.JsonSerializer.IsReflectionEnabledByDefault feature switch is " +
					"off), so event payloads cannot be serialized without a source-generated type-info " +
					"resolver. Register the application's source-generated JsonSerializerContext with " +
					"AddAotEventSerializer(context), or pass it to this component's type-info resolver option.");
			}

			return false;
		}

		jsonOptions.TypeInfoResolver = resolver;
		jsonOptions.MakeReadOnly();
		return true;
	}

	/// <summary>
	/// Writes event metadata a property at a time, resolving each value against its own runtime type through
	/// the resolver carried by the supplied options.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Metadata is an <c>IDictionary&lt;string, object&gt;</c>, and the reflection serializer writes each
	/// value as its runtime type. Source generation resolves nothing at run time, so the dictionary cannot
	/// simply be handed to the resolver: the honest form of "each value as its runtime type" is to write the
	/// object here and look up <see cref="System.Text.Json.Serialization.Metadata.JsonTypeInfo"/> per value.
	/// Declaring <c>Dictionary&lt;string, object&gt;</c> on a context instead would compile and then throw on
	/// the very values it appeared to cover.
	/// </para>
	/// <para>
	/// With canonical value metadata the output matches the reflection path. A forwarding resolver may
	/// return metadata bound to a child context: that metadata owns each value's nested representation.
	/// Keys are written verbatim, the outer writer inherits the encoder and indentation from the supplied options, and a
	/// null value is written as an explicit <c>null</c> -- <see cref="JsonIgnoreCondition.WhenWritingNull"/>
	/// governs object properties, not dictionary entries, so the reflection path emits it too.
	/// </para>
	/// <para>
	/// Call this only when <see cref="TryApplyTypeInfoResolver(JsonSerializerOptions, System.Text.Json.Serialization.Metadata.IJsonTypeInfoResolver?)"/> reported that a resolver was attached; with
	/// no resolver the reflection path (<c>JsonSerializer.SerializeToUtf8Bytes(metadata, jsonOptions)</c>) is
	/// the equivalent and cheaper form.
	/// </para>
	/// </remarks>
	/// <param name="metadata">The event metadata to write.</param>
	/// <param name="jsonOptions">The canonical serializer options carrying the host's resolver.</param>
	/// <returns>The UTF-8 encoded metadata object.</returns>
	public static byte[] SerializeMetadataWithResolver(
		IDictionary<string, object> metadata,
		JsonSerializerOptions jsonOptions)
	{
		ArgumentNullException.ThrowIfNull(metadata);
		ArgumentNullException.ThrowIfNull(jsonOptions);

		var buffer = new System.Buffers.ArrayBufferWriter<byte>();

		using (var writer = new Utf8JsonWriter(
			buffer,
			new JsonWriterOptions { Encoder = jsonOptions.Encoder, Indented = jsonOptions.WriteIndented }))
		{
			writer.WriteStartObject();

			foreach (var entry in metadata)
			{
				writer.WritePropertyName(entry.Key);

				if (entry.Value is null)
				{
					writer.WriteNullValue();
					continue;
				}

				var valueType = entry.Value.GetType();
				var typeInfo = jsonOptions.TypeInfoResolver?.GetTypeInfo(valueType, jsonOptions)
					?? throw new NotSupportedException($"No generated JSON metadata is configured for metadata value type '{valueType.FullName}'.");
				if (typeInfo.Type != valueType)
				{
					throw new InvalidOperationException($"The JSON metadata resolver returned '{typeInfo.Type.FullName}' for metadata value type '{valueType.FullName}'.");
				}

				// The explicit metadata overload accepts valid forwarding metadata whose options belong
				// to a child context. JsonSerializerOptions.GetTypeInfo would reject that composition.
				JsonSerializer.Serialize(writer, entry.Value, typeInfo);
			}

			writer.WriteEndObject();
		}

		return buffer.WrittenSpan.ToArray();
	}

	[UnconditionalSuppressMessage("AOT", "IL3050:RequiresDynamicCode",
		Justification = "Canonical is the reflection-based event-serialization contract (matching CreateCanonicalOptions); the AOT opt-in is enforced where the reflection serializer is constructed.")]
	[UnconditionalSuppressMessage("Trimming", "IL2026:RequiresUnreferencedCode",
		Justification = "Canonical is the reflection-based event-serialization contract; the explicit DefaultJsonTypeInfoResolver is the default reflection resolver, consistent with CreateCanonicalOptions.")]
	private static JsonSerializerOptions CreateFrozenCanonicalOptions()
	{
		var options = CreateCanonicalOptions();

		// Canonical is the REFLECTION event serializer for arbitrary consumer event types (unknown at
		// framework build). MakeReadOnly() throws InvalidOperationException on a null TypeInfoResolver, and
		// this runs in the static initializer of Canonical — so freezing without a resolver would fault the
		// whole type (TypeInitializationException) on first access. Attach the default reflection resolver
		// EXPLICITLY (not MakeReadOnly(populateMissingResolver: true), which re-throws at the cctor under
		// reflection-disabled Native AOT). Explicit construction never faults the cctor; it degrades honestly
		// only at an actual serialize of a non-source-generated type under AOT. Native-AOT consumers use the
		// source-generated event context, not this instance.
		options.TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver();
		options.MakeReadOnly();
		return options;
	}

	// Merely invoking the generated writer must not initialize the legacy reflection singleton.
	private static class LegacyCanonicalHolder
	{
		internal static readonly JsonSerializerOptions Value = CreateFrozenCanonicalOptions();
	}

}
