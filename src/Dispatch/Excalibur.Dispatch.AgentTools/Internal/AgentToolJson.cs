// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Buffers;
using System.ComponentModel;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Excalibur.Dispatch.AgentTools.Internal;

/// <summary>
/// The one JSON contract for tools. The schema a model is shown and the reader that turns its arguments into a
/// message are both derived from the single options instance built here, so they cannot describe two contracts.
/// </summary>
internal static class AgentToolJson
{
	/// <summary>
	/// Builds the options every tool shares, over the application's type metadata, with the strictness tools need.
	/// </summary>
	/// <remarks>
	/// The application's own context usually has to stay tolerant, because it also reads stored events written by
	/// older versions. A tool call is the opposite case: a model that omits an argument or invents one must be
	/// told, not given a default. So only the resolver's knowledge of the types is taken from the application and
	/// every behaviour is set here.
	/// </remarks>
	internal static JsonSerializerOptions CreateOptions(IJsonTypeInfoResolver? resolver, IEnumerable<JsonConverter> enumConverters)
	{
		var options = new JsonSerializerOptions
		{
			PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
			UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
			RespectNullableAnnotations = true,
			RespectRequiredConstructorParameters = true,
			AllowDuplicateProperties = false,
		};

		var seen = new HashSet<Type>();
		foreach (var converter in enumConverters)
		{
			if (seen.Add(converter.GetType()))
			{
				options.Converters.Add(converter);
			}
		}

		if (resolver is not null)
		{
			options.TypeInfoResolver = resolver;
			options.MakeReadOnly();
		}

		return options;
	}

	/// <summary>
	/// Gets the metadata for a type, or <see langword="null"/> when the contract does not describe it.
	/// </summary>
	internal static JsonTypeInfo? FindTypeInfo(JsonSerializerOptions options, Type type)
	{
		try
		{
			return options.TryGetTypeInfo(type, out var typeInfo) ? typeInfo : null;
		}
		catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException)
		{
			return null;
		}
	}

	/// <summary>
	/// Exports the schema of a type from the same metadata the reader uses.
	/// </summary>
	internal static JsonNode ExportSchema(JsonTypeInfo typeInfo, IReadOnlyDictionary<string, string>? memberDescriptions)
	{
		var rootType = typeInfo.Type;
		var exporterOptions = new JsonSchemaExporterOptions
		{
			TreatNullObliviousAsNonNullable = true,
			TransformSchemaNode = (context, node) => Transform(context, node, rootType, memberDescriptions),
		};

		var schema = typeInfo.GetJsonSchemaAsNode(exporterOptions);
		return InlineReferences(schema, schema, depth: 0);
	}

	/// <summary>
	/// Replaces every reference to an earlier node with a copy of that node. The exporter writes a type it has
	/// already described as a reference; several model providers do not follow references in a tool schema.
	/// Recursive types are refused at start-up, so the copy always ends.
	/// </summary>
	private static JsonNode InlineReferences(JsonNode root, JsonNode node, int depth)
	{
		if (depth > 64)
		{
			throw new InvalidOperationException("The tool schema refers to itself. Recursive types are not supported as tool arguments or results.");
		}

		switch (node)
		{
			case JsonObject value when value["$ref"] is JsonValue reference && reference.TryGetValue<string>(out var pointer):
				var copy = InlineReferences(root, Resolve(root, pointer).DeepClone(), depth + 1);
				if (copy is JsonObject target)
				{
					foreach (var member in value)
					{
						if (member.Key != "$ref" && member.Value is not null)
						{
							target[member.Key] = member.Value.DeepClone();
						}
					}
				}

				return copy;
			case JsonObject value:
				foreach (var key in value.Select(static member => member.Key).ToArray())
				{
					if (value[key] is { } child)
					{
						var replaced = InlineReferences(root, child, depth + 1);
						if (!ReferenceEquals(replaced, child))
						{
							value[key] = replaced;
						}
					}
				}

				return node;
			case JsonArray array:
				for (var index = 0; index < array.Count; index++)
				{
					if (array[index] is { } child)
					{
						var replaced = InlineReferences(root, child, depth + 1);
						if (!ReferenceEquals(replaced, child))
						{
							array[index] = replaced;
						}
					}
				}

				return node;
			default:
				return node;
		}
	}

	private static JsonNode Resolve(JsonNode root, string pointer)
	{
		var current = root;
		foreach (var segment in pointer.TrimStart('#').Split('/', StringSplitOptions.RemoveEmptyEntries))
		{
			var name = segment.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
			current = current switch
			{
				JsonObject value when value[name] is { } member => member,
				JsonArray array when int.TryParse(name, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var index)
					&& index < array.Count && array[index] is { } item => item,
				_ => throw new InvalidOperationException("The tool schema contains a reference that cannot be resolved."),
			};
		}

		return current;
	}

	internal static JsonElement ToElement(JsonNode node)
	{
		var buffer = new ArrayBufferWriter<byte>();
		using (var writer = new Utf8JsonWriter(buffer))
		{
			node.WriteTo(writer);
		}

		using var document = JsonDocument.Parse(buffer.WrittenMemory);
		return document.RootElement.Clone();
	}

	/// <summary>
	/// Turns a model's arguments into a message through the contract. Nothing but the contract decides acceptance.
	/// </summary>
	/// <returns><see langword="true"/> when the contract accepted the arguments.</returns>
	internal static bool TryRead(
		IEnumerable<KeyValuePair<string, object?>> arguments,
		JsonTypeInfo typeInfo,
		JsonElement schema,
		out object? message,
		out ArgumentError error)
	{
		message = null;
		var buffer = new ArrayBufferWriter<byte>();
		using (var writer = new Utf8JsonWriter(buffer))
		{
			writer.WriteStartObject();
			foreach (var pair in arguments)
			{
				writer.WritePropertyName(pair.Key);
				if (!TryWriteValue(writer, pair.Value))
				{
					error = new ArgumentError(pair.Key, $"Argument '{pair.Key}' was supplied in a form this tool cannot read. Supply it as a JSON value.");
					return false;
				}
			}

			writer.WriteEndObject();
		}

		try
		{
			message = JsonSerializer.Deserialize(buffer.WrittenSpan, typeInfo);
		}
		catch (JsonException ex)
		{
			error = Diagnose(buffer.WrittenMemory, schema, ex.Path);
			return false;
		}
		catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NotSupportedException or FormatException)
		{
			// The message type's own constructor refused a value. Its text is the application's and is not shown.
			error = Diagnose(buffer.WrittenMemory, schema, path: null);
			return false;
		}

		if (message is null)
		{
			error = new ArgumentError(null, GenericArgumentError);
			return false;
		}

		error = default;
		return true;
	}

	private const string GenericArgumentError = "The arguments do not match this tool's schema. Compare them with the schema and call again.";

	private static bool TryWriteValue(Utf8JsonWriter writer, object? value)
	{
		switch (value)
		{
			case null: writer.WriteNullValue(); return true;
			case JsonElement element when element.ValueKind != JsonValueKind.Undefined: element.WriteTo(writer); return true;
			case JsonNode node: node.WriteTo(writer); return true;
			case string text: writer.WriteStringValue(text); return true;
			case bool flag: writer.WriteBooleanValue(flag); return true;
			case int number: writer.WriteNumberValue(number); return true;
			case long number: writer.WriteNumberValue(number); return true;
			case double number when double.IsFinite(number): writer.WriteNumberValue(number); return true;
			case float number when float.IsFinite(number): writer.WriteNumberValue(number); return true;
			case decimal number: writer.WriteNumberValue(number); return true;
			default: return false;
		}
	}

	/// <summary>
	/// Words the refusal for the model: the argument's name and the JSON type the schema expects. It never decides
	/// acceptance and never repeats the serializer's own text, which names types and paths from the code.
	/// </summary>
	private static ArgumentError Diagnose(ReadOnlyMemory<byte> json, JsonElement schema, string? path)
	{
		if (schema.ValueKind != JsonValueKind.Object
			|| !schema.TryGetProperty("properties", out var properties)
			|| properties.ValueKind != JsonValueKind.Object)
		{
			return new ArgumentError(null, GenericArgumentError);
		}

		using var document = JsonDocument.Parse(json);
		var root = document.RootElement;

		foreach (var supplied in root.EnumerateObject())
		{
			if (!properties.TryGetProperty(supplied.Name, out _))
			{
				return new ArgumentError(supplied.Name, $"Argument '{supplied.Name}' is not an argument of this tool. Remove it and call again.");
			}
		}

		if (schema.TryGetProperty("required", out var required) && required.ValueKind == JsonValueKind.Array)
		{
			foreach (var name in required.EnumerateArray())
			{
				var memberName = name.GetString();
				if (memberName is not null && !root.TryGetProperty(memberName, out _))
				{
					return new ArgumentError(memberName, $"Argument '{memberName}' is required ({Expected(properties, memberName)}). Supply it and call again.");
				}
			}
		}

		foreach (var supplied in root.EnumerateObject())
		{
			if (properties.TryGetProperty(supplied.Name, out var memberSchema) && !MatchesType(supplied.Value, memberSchema))
			{
				return new ArgumentError(supplied.Name, $"Argument '{supplied.Name}' must be {Expected(properties, supplied.Name)}. Correct it and call again.");
			}
		}

		// The problem is inside a value. The serializer's path starts with the argument's JSON name.
		var member = FirstSegment(path);
		if (member is not null && properties.TryGetProperty(member, out _))
		{
			return new ArgumentError(member, $"Argument '{member}' has a value this tool does not accept (expected {Expected(properties, member)}). Correct it and call again.");
		}

		return new ArgumentError(null, GenericArgumentError);
	}

	private static string? FirstSegment(string? path)
	{
		if (path is null || !path.StartsWith("$.", StringComparison.Ordinal))
		{
			return null;
		}

		var end = path.AsSpan(2).IndexOfAny('.', '[');
		return end < 0 ? path[2..] : path.Substring(2, end);
	}

	private static string Expected(JsonElement properties, string member)
	{
		if (!properties.TryGetProperty(member, out var memberSchema) || memberSchema.ValueKind != JsonValueKind.Object)
		{
			return "a value matching the schema";
		}

		if (memberSchema.TryGetProperty("enum", out var values) && values.ValueKind == JsonValueKind.Array)
		{
			var text = new StringBuilder("one of: ");
			var first = true;
			foreach (var value in values.EnumerateArray())
			{
				if (value.ValueKind != JsonValueKind.String)
				{
					continue;
				}

				_ = text.Append(first ? string.Empty : ", ").Append(value.GetString());
				first = false;
			}

			return text.ToString();
		}

		if (memberSchema.TryGetProperty("type", out var type))
		{
			if (type.ValueKind == JsonValueKind.String)
			{
				return type.GetString()!;
			}

			if (type.ValueKind == JsonValueKind.Array)
			{
				return string.Join(" or ", type.EnumerateArray().Select(static t => t.GetString()));
			}
		}

		return "a value matching the schema";
	}

	private static bool MatchesType(JsonElement value, JsonElement memberSchema)
	{
		if (memberSchema.ValueKind != JsonValueKind.Object || !memberSchema.TryGetProperty("type", out var type))
		{
			return true;
		}

		if (type.ValueKind == JsonValueKind.String)
		{
			return MatchesTypeName(value, type.GetString());
		}

		if (type.ValueKind == JsonValueKind.Array)
		{
			foreach (var candidate in type.EnumerateArray())
			{
				if (MatchesTypeName(value, candidate.GetString()))
				{
					return true;
				}
			}

			return false;
		}

		return true;
	}

	private static bool MatchesTypeName(JsonElement value, string? typeName) => typeName switch
	{
		"string" => value.ValueKind == JsonValueKind.String,
		"boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
		"number" => value.ValueKind == JsonValueKind.Number,
		"integer" => value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number) && decimal.Truncate(number) == number,
		"object" => value.ValueKind == JsonValueKind.Object,
		"array" => value.ValueKind == JsonValueKind.Array,
		"null" => value.ValueKind == JsonValueKind.Null,
		_ => true,
	};

	private static JsonNode Transform(
		JsonSchemaExporterContext context,
		JsonNode node,
		Type rootType,
		IReadOnlyDictionary<string, string>? memberDescriptions)
	{
		var type = context.TypeInfo.Type;
		var core = Nullable.GetUnderlyingType(type) ?? type;

		if (EnumSchema(type) is { } enumSchema)
		{
			node = enumSchema;
		}
		else if (node is JsonObject described)
		{
			if (TryGetIntegerRange(core, out var minimum, out var maximum))
			{
				// The reader refuses an integer outside the member's range, so the schema states the range.
				described["minimum"] = minimum;
				described["maximum"] = maximum;
			}

			// The exporter leaves out the element schema of a collection whose elements it cannot describe,
			// which is every collection of a declared enum. Without it the schema would allow any element
			// while the reader allows only the enum's names.
			if (context.TypeInfo.ElementType is { } elementType && EnumSchema(elementType) is { } elementSchema)
			{
				var keyword = context.TypeInfo.Kind == JsonTypeInfoKind.Dictionary ? "additionalProperties" : "items";
				if (!described.ContainsKey(keyword))
				{
					described[keyword] = elementSchema;
				}
			}
		}

		if (context.PropertyInfo is { } property
			&& node is JsonObject target
			&& !target.ContainsKey("description")
			&& Describe(property, rootType, memberDescriptions) is { } description)
		{
			target["description"] = description;
		}

		return node;
	}

	/// <summary>
	/// The schema of an enum, or of a nullable enum: its member names, from the same list the enum converter
	/// reads against. <see langword="null"/> for any other type.
	/// </summary>
	private static JsonObject? EnumSchema(Type type)
	{
		var underlying = Nullable.GetUnderlyingType(type);
		var core = underlying ?? type;
		if (!core.IsEnum)
		{
			return null;
		}

		var names = new JsonArray();
		foreach (var name in Enum.GetNames(core))
		{
			names.Add((JsonNode?)JsonValue.Create(name));
		}

		var schema = new JsonObject();
		if (underlying is null)
		{
			schema["type"] = "string";
		}
		else
		{
			schema["type"] = new JsonArray("string", "null");
			names.Add(null);
		}

		schema["enum"] = names;
		return schema;
	}

	private static string? Describe(JsonPropertyInfo property, Type rootType, IReadOnlyDictionary<string, string>? memberDescriptions)
	{
		var provider = property.AttributeProvider;
		if (provider is not null)
		{
			var attributes = provider.GetCustomAttributes(typeof(DescriptionAttribute), inherit: false);
			if (attributes.Length > 0 && attributes[0] is DescriptionAttribute { Description.Length: > 0 } attribute)
			{
				return attribute.Description;
			}
		}

		if (memberDescriptions is null || property.DeclaringType != rootType)
		{
			return null;
		}

		if (provider is MemberInfo member && memberDescriptions.TryGetValue(member.Name, out var byMember))
		{
			return byMember;
		}

		foreach (var entry in memberDescriptions)
		{
			if (string.Equals(JsonNamingPolicy.CamelCase.ConvertName(entry.Key), property.Name, StringComparison.Ordinal))
			{
				return entry.Value;
			}
		}

		return null;
	}

	private static bool TryGetIntegerRange(Type type, out JsonNode minimum, out JsonNode maximum)
	{
		(minimum, maximum) = Type.GetTypeCode(type) switch
		{
			TypeCode.SByte => (JsonValue.Create(sbyte.MinValue), JsonValue.Create(sbyte.MaxValue)),
			TypeCode.Byte => (JsonValue.Create(byte.MinValue), JsonValue.Create(byte.MaxValue)),
			TypeCode.Int16 => (JsonValue.Create(short.MinValue), JsonValue.Create(short.MaxValue)),
			TypeCode.UInt16 => (JsonValue.Create(ushort.MinValue), JsonValue.Create(ushort.MaxValue)),
			TypeCode.Int32 => (JsonValue.Create(int.MinValue), JsonValue.Create(int.MaxValue)),
			TypeCode.UInt32 => (JsonValue.Create(uint.MinValue), JsonValue.Create(uint.MaxValue)),
			TypeCode.Int64 => (JsonValue.Create(long.MinValue), JsonValue.Create(long.MaxValue)),
			TypeCode.UInt64 => (JsonValue.Create(ulong.MinValue), JsonValue.Create(ulong.MaxValue)),
			_ => ((JsonNode)null!, (JsonNode)null!),
		};

		return minimum is not null && !type.IsEnum;
	}
}

/// <summary>
/// A refusal of the arguments, worded for the model.
/// </summary>
internal readonly record struct ArgumentError(string? Member, string Message);
