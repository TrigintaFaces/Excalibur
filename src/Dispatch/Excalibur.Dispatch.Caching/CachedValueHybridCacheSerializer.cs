// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Buffers;
using System.Text.Json;

using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Options;

namespace Excalibur.Dispatch.Caching;

/// <summary>
/// The <see cref="HybridCache"/> serializer for the caching middleware's <see cref="CachedValue"/> entries.
/// </summary>
/// <remarks>
/// <para>
/// HybridCache serializes every entry of a mutable type, for its in-memory tier as well as for a distributed one, through
/// the <see cref="IHybridCacheSerializer{T}"/> registered for that type. Registering this one keeps the envelope off
/// reflection-based <see cref="JsonSerializer"/> entirely: the envelope is written and read by hand, and the cached value is
/// written with the metadata <see cref="CacheOptions.SerializerOptions"/> supplies for its runtime type.
/// </para>
/// <para>
/// The value is read back as a <see cref="JsonElement"/>. The stored type name is never resolved here, because it rides on
/// the cache entry; the middleware types the value from the requesting message's own declared response type instead.
/// </para>
/// </remarks>
/// <param name="options">The cache options carrying the serializer options the value is written with.</param>
internal sealed class CachedValueHybridCacheSerializer(IOptions<CacheOptions> options) : IHybridCacheSerializer<CachedValue>
{
	internal const string ShouldCachePropertyName = "ShouldCache";
	internal const string HasExecutedPropertyName = "HasExecuted";
	internal const string TypeNamePropertyName = "TypeName";
	internal const string ValuePropertyName = "Value";

	/// <remarks>
	/// Persisted because the read side uses it to decline an entry stored by a different action type. A serializer that
	/// drops it makes every entry unattributable, which reads as a permanent cache miss rather than as an error.
	/// </remarks>
	internal const string ActionTypeNamePropertyName = "ActionTypeName";

	internal const string TagStampsPropertyName = "TagStamps";

	private readonly JsonSerializerOptions _serializerOptions = options.Value.SerializerOptions;

	/// <inheritdoc />
	public CachedValue Deserialize(ReadOnlySequence<byte> source)
	{
		var reader = new Utf8JsonReader(source);
		if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
		{
			throw new JsonException(Resources.CachedValueJsonConverter_ExpectedStartObjectToken);
		}

		object? value = null;
		var shouldCache = false;
		var hasExecuted = false;
		string? typeName = null;
		string? actionTypeName = null;
		Dictionary<string, string>? tagStamps = null;

		while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
		{
			if (reader.TokenType != JsonTokenType.PropertyName)
			{
				throw new JsonException(Resources.CachedValueJsonConverter_ExpectedPropertyNameToken);
			}

			var propertyName = reader.GetString();
			_ = reader.Read();

			switch (propertyName)
			{
				case ShouldCachePropertyName:
					shouldCache = reader.GetBoolean();
					break;
				case HasExecutedPropertyName:
					hasExecuted = reader.GetBoolean();
					break;
				case TypeNamePropertyName:
					typeName = reader.GetString();
					break;
				case ActionTypeNamePropertyName:
					actionTypeName = reader.GetString();
					break;
				case TagStampsPropertyName:
					tagStamps = ReadTagStamps(ref reader);
					break;
				case ValuePropertyName:
					value = reader.TokenType == JsonTokenType.Null ? null : JsonElement.ParseValue(ref reader);
					break;
				default:
					reader.Skip();
					break;
			}
		}

		return new CachedValue
		{
			Value = value,
			ShouldCache = shouldCache,
			HasExecuted = hasExecuted,
			TypeName = typeName,
			ActionTypeName = actionTypeName,
			TagStamps = tagStamps,
		};
	}

	/// <inheritdoc />
	/// <exception cref="NotSupportedException">
	/// A cacheable value's runtime type has no metadata in <see cref="CacheOptions.SerializerOptions"/>. The caching
	/// middleware marks such a value not cacheable before it is stored, so this is reached only by a caller that bypasses it.
	/// </exception>
	public void Serialize(CachedValue value, IBufferWriter<byte> target)
	{
		ArgumentNullException.ThrowIfNull(value);
		ArgumentNullException.ThrowIfNull(target);

		using var writer = new Utf8JsonWriter(target);
		writer.WriteStartObject();
		writer.WriteBoolean(ShouldCachePropertyName, value.ShouldCache);
		writer.WriteBoolean(HasExecutedPropertyName, value.HasExecuted);

		if (value.TypeName is not null)
		{
			writer.WriteString(TypeNamePropertyName, value.TypeName);
		}

		if (value.ActionTypeName is not null)
		{
			writer.WriteString(ActionTypeNamePropertyName, value.ActionTypeName);
		}

		if (value.TagStamps is not null)
		{
			writer.WriteStartObject(TagStampsPropertyName);
			foreach (var (tag, stamp) in value.TagStamps)
			{
				writer.WriteString(tag, stamp);
			}

			writer.WriteEndObject();
		}

		// A non-cacheable marker is read back only to learn that it is not cacheable, so its value is not written: the
		// middleware never serves it, and a value the options cannot describe stays unserialized.
		writer.WritePropertyName(ValuePropertyName);
		if (value.Value is null || !value.ShouldCache)
		{
			writer.WriteNullValue();
		}
		else
		{
			JsonSerializer.Serialize(writer, value.Value, _serializerOptions.GetTypeInfo(value.Value.GetType()));
		}

		writer.WriteEndObject();
	}

	private static Dictionary<string, string>? ReadTagStamps(ref Utf8JsonReader reader)
	{
		if (reader.TokenType == JsonTokenType.Null)
		{
			return null;
		}

		if (reader.TokenType != JsonTokenType.StartObject)
		{
			throw new JsonException(Resources.CachedValueJsonConverter_ExpectedStartObjectToken);
		}

		var map = new Dictionary<string, string>(StringComparer.Ordinal);
		while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
		{
			var tag = reader.GetString() ?? string.Empty;
			_ = reader.Read();
			map[tag] = reader.GetString() ?? string.Empty;
		}

		return map;
	}
}
