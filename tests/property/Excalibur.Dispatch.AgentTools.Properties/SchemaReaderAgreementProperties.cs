// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

using Excalibur.Dispatch.AgentTools.Internal;

using Shouldly;

using Xunit;

namespace Excalibur.Dispatch.AgentTools.Properties;

/// <summary>
/// The schema a model is shown and the reader that turns its arguments into a message must describe ONE
/// contract. For each message shape, generated documents are put to both:
/// <list type="bullet">
/// <item><b>P1</b> every document the reader accepts validates against the exported schema;</item>
/// <item><b>P2</b> every document that validates is accepted by the reader.</item>
/// </list>
/// </summary>
/// <remarks>
/// <para>
/// <b>What is generated.</b> The message SHAPES are a fixed family declared below, because each needs
/// source-generated JSON metadata, which exists only at compile time. The family covers a renamed member, a
/// required member, an optional member, nullable members, enums, a nested record, a nested list and a
/// dictionary. The DOCUMENTS are generated: first a document the schema allows, then zero to three random
/// mutations (drop a member, add an unknown member, replace a value with a value of another kind, change an
/// enum's casing, push an integer out of range, respell a member name), so both sides are asked about
/// documents near the boundary and not only about valid ones.
/// </para>
/// <para>
/// <b>Stated one-way leaves</b> (P2 is not asserted across them; each is a loud refusal by the reader, never a
/// wrong value): an integer written with a fraction or an exponent (<c>1.0</c>), which JSON Schema calls an
/// integer and the reader refuses; and a string at a <c>format</c> leaf that is not one of the known
/// well-formed samples, because a validator does not assert <c>format</c>. A document with such a string is
/// counted and excluded from P2 only.
/// </para>
/// <para>
/// <b>A failure reproduces.</b> Every case is generated from a printed seed.
/// </para>
/// </remarks>
[Trait("Category", "Property")]
public sealed class SchemaReaderAgreementProperties
{
	private const int RootSeed = 20261130;
	private const int CasesPerShape = 600;

	public static TheoryData<string> Shapes => new(["flat", "nullable", "enums", "nested", "renamed", "required_init", "transfer"]);

	[Theory]
	[MemberData(nameof(Shapes))]
	public void Accept_exactly_the_documents_the_exported_schema_allows(string shape)
	{
		var options = AgentToolJson.CreateOptions(PropertyJson.Default, [new AgentToolEnumConverter<Colour>()]);
		var typeInfo = AgentToolJson.FindTypeInfo(options, TypeOf(shape)).ShouldNotBeNull();
		var schema = AgentToolJson.ToElement(AgentToolJson.ExportSchema(typeInfo, memberDescriptions: null));

		int accepted = 0, refused = 0, formatUnchecked = 0;
		for (var caseIndex = 0; caseIndex < CasesPerShape; caseIndex++)
		{
			var seed = RootSeed + (StringComparer.Ordinal.GetHashCode(shape) % 1000) + caseIndex;
			var random = new Random(seed);
			var document = DocumentGenerator.Generate(schema, random);
			var mutations = random.Next(4);
			for (var mutation = 0; mutation < mutations; mutation++)
			{
				DocumentGenerator.Mutate(document, random);
			}

			var element = AgentToolJson.ToElement(document);
			var verdict = SchemaValidator.Validate(schema, element);
			var readerAccepts = AgentToolJson.TryRead(Arguments(element), typeInfo, schema, out _, out _);
			var where = $"Shape '{shape}', seed {seed.ToString(CultureInfo.InvariantCulture)}, document {element.GetRawText()}";

			if (readerAccepts)
			{
				accepted++;
				verdict.ShouldNotBe(Verdict.Invalid, $"P1: the reader ACCEPTED a document the schema does not allow. {where}");
			}
			else
			{
				refused++;
				if (verdict == Verdict.ValidFormatUnchecked)
				{
					formatUnchecked++;
				}
				else
				{
					verdict.ShouldBe(Verdict.Invalid, $"P2: the reader REFUSED a document the schema allows. {where}");
				}
			}
		}

		// Both sides of the boundary were reached, or the property measured nothing.
		accepted.ShouldBeGreaterThan(CasesPerShape / 10, "too few accepted documents were generated");
		refused.ShouldBeGreaterThan(CasesPerShape / 10, "too few refused documents were generated");
		formatUnchecked.ShouldBeLessThan(CasesPerShape / 4, "too many documents fell on the stated format leaf");
	}

	[Fact]
	public void Keep_a_validator_that_can_tell_documents_apart()
	{
		using var schema = JsonDocument.Parse(
			"""{"type":"object","properties":{"a":{"type":"integer","minimum":0,"maximum":9},"b":{"type":["string","null"],"enum":["X",null]}},"required":["a"],"additionalProperties":false}""");

		Verdict Of(string json)
		{
			using var document = JsonDocument.Parse(json);
			return SchemaValidator.Validate(schema.RootElement, document.RootElement);
		}

		Of("""{"a":3}""").ShouldBe(Verdict.Valid);
		Of("""{"a":3,"b":null}""").ShouldBe(Verdict.Valid);
		Of("""{"b":"X"}""").ShouldBe(Verdict.Invalid);
		Of("""{"a":10}""").ShouldBe(Verdict.Invalid);
		Of("""{"a":1.0}""").ShouldBe(Verdict.Invalid);
		Of("""{"a":"3"}""").ShouldBe(Verdict.Invalid);
		Of("""{"a":3,"b":"x"}""").ShouldBe(Verdict.Invalid);
		Of("""{"a":3,"c":1}""").ShouldBe(Verdict.Invalid);

		using var unknown = JsonDocument.Parse("""{"pattern":"^a$"}""");
		using var anything = JsonDocument.Parse("1");
		Should.Throw<NotSupportedException>(() => SchemaValidator.Validate(unknown.RootElement, anything.RootElement));
	}

	[Theory]
	[MemberData(nameof(Shapes))]
	public void Export_a_schema_with_no_references(string shape)
	{
		var options = AgentToolJson.CreateOptions(PropertyJson.Default, [new AgentToolEnumConverter<Colour>()]);
		var typeInfo = AgentToolJson.FindTypeInfo(options, TypeOf(shape)).ShouldNotBeNull();

		AgentToolJson.ExportSchema(typeInfo, memberDescriptions: null).ToJsonString().ShouldNotContain("$ref");
	}

	private static Type TypeOf(string shape) => shape switch
	{
		"flat" => typeof(Flat),
		"nullable" => typeof(WithNullable),
		"enums" => typeof(WithEnums),
		"nested" => typeof(Nested),
		"renamed" => typeof(Renamed),
		"required_init" => typeof(RequiredInit),
		_ => typeof(Transfer),
	};

	private static IEnumerable<KeyValuePair<string, object?>> Arguments(JsonElement document)
	{
		foreach (var property in document.EnumerateObject())
		{
			yield return new KeyValuePair<string, object?>(property.Name, property.Value);
		}
	}
}

/// <summary>
/// Generates a document a schema allows, and mutates documents toward the boundary.
/// </summary>
internal static class DocumentGenerator
{
	private static readonly string[] Words = ["", "a", "Alpha", "red", "Red", "RED", "0", "1", " padded ", "null", "é", "x\"y"];

	internal static JsonObject Generate(JsonElement schema, Random random) => (JsonObject)Value(schema, random)!;

	internal static void Mutate(JsonObject document, Random random)
	{
		var (container, key) = PickSlot(document, random);
		switch (random.Next(7))
		{
			case 0 when key is not null:
				_ = container.Remove(key);
				break;
			case 1:
				container["extra" + random.Next(3).ToString(CultureInfo.InvariantCulture)] = RandomValue(random);
				break;
			case 2 when key is not null:
				container[key] = RandomValue(random);
				break;
			case 3 when key is not null && container[key] is JsonValue text && text.TryGetValue<string>(out var word):
				container[key] = random.Next(2) == 0 ? word.ToUpperInvariant() : char.ToLowerInvariant(word.Length == 0 ? 'x' : word[0]) + (word.Length == 0 ? string.Empty : word[1..]);
				break;
			case 4 when key is not null && container[key] is JsonValue number && number.GetValueKind() == JsonValueKind.Number:
				container[key] = random.Next(4) switch
				{
					0 => JsonValue.Create(decimal.Parse("9223372036854775808", CultureInfo.InvariantCulture)),
					1 => JsonValue.Create(-1),
					2 => JsonValue.Create(256),
					_ => JsonValue.Create(3_000_000_000L),
				};
				break;
			case 5 when key is not null:
				var moved = container[key]?.DeepClone();
				_ = container.Remove(key);
				container[char.ToUpperInvariant(key[0]) + key[1..]] = moved;
				break;
			case 6 when key is not null:
				container[key] = null;
				break;
		}
	}

	private static (JsonObject Container, string? Key) PickSlot(JsonObject root, Random random)
	{
		var objects = new List<JsonObject>();
		Collect(root, objects);
		var container = objects[random.Next(objects.Count)];
		var keys = container.Select(static pair => pair.Key).ToArray();
		return (container, keys.Length == 0 ? null : keys[random.Next(keys.Length)]);
	}

	private static void Collect(JsonNode? node, List<JsonObject> objects)
	{
		switch (node)
		{
			case JsonObject value:
				objects.Add(value);
				foreach (var member in value)
				{
					Collect(member.Value, objects);
				}

				break;
			case JsonArray array:
				foreach (var item in array)
				{
					Collect(item, objects);
				}

				break;
		}
	}

	private static JsonNode? RandomValue(Random random) => random.Next(8) switch
	{
		0 => null,
		1 => JsonValue.Create(Words[random.Next(Words.Length)]),
		2 => JsonValue.Create(random.Next(-5, 300)),
		3 => JsonValue.Create(random.Next(2) == 0),
		4 => new JsonObject(),
		5 => new JsonArray(),
		6 => JsonValue.Create(1.5m),
		_ => new JsonArray(JsonValue.Create("Red"), JsonValue.Create(7)),
	};

	private static JsonNode? Value(JsonElement schema, Random random)
	{
		if (schema.ValueKind == JsonValueKind.True)
		{
			return RandomValue(random);
		}

		if (schema.TryGetProperty("enum", out var allowed))
		{
			var choice = allowed[random.Next(allowed.GetArrayLength())];
			return choice.ValueKind == JsonValueKind.Null ? null : JsonValue.Create(choice.GetString());
		}

		if (!schema.TryGetProperty("type", out var type))
		{
			throw new NotSupportedException("The generator met a schema node with no type: " + schema.GetRawText());
		}

		string typeName;
		if (type.ValueKind == JsonValueKind.Array)
		{
			typeName = type[random.Next(type.GetArrayLength())].GetString()!;
		}
		else
		{
			typeName = type.GetString()!;
		}

		switch (typeName)
		{
			case "null":
				return null;
			case "boolean":
				return JsonValue.Create(random.Next(2) == 0);
			case "string":
				return JsonValue.Create(schema.TryGetProperty("format", out var format)
					? Samples.Pick(format.GetString()!, random)
					: Words[random.Next(Words.Length)]);
			case "integer":
				var minimum = schema.TryGetProperty("minimum", out var low) ? low.GetDecimal() : -1000m;
				var maximum = schema.TryGetProperty("maximum", out var high) ? high.GetDecimal() : 1000m;
				return random.Next(5) switch
				{
					0 => JsonValue.Create(minimum),
					1 => JsonValue.Create(maximum),
					_ => JsonValue.Create(decimal.Max(minimum, decimal.Min(maximum, random.Next(-200, 200)))),
				};
			case "number":
				return random.Next(3) == 0 ? JsonValue.Create(random.Next(-1000, 1000)) : JsonValue.Create(decimal.Round((decimal)(random.NextDouble() * 2000) - 1000, 4));
			case "array":
				var array = new JsonArray();
				for (var index = random.Next(4); index > 0; index--)
				{
					array.Add(Value(schema.GetProperty("items"), random));
				}

				return array;
			case "object":
				var value = new JsonObject();
				var required = schema.TryGetProperty("required", out var names)
					? names.EnumerateArray().Select(static name => name.GetString()!).ToHashSet(StringComparer.Ordinal)
					: [];
				if (schema.TryGetProperty("properties", out var properties))
				{
					foreach (var property in properties.EnumerateObject())
					{
						if (required.Contains(property.Name) || random.Next(3) != 0)
						{
							value[property.Name] = Value(property.Value, random);
						}
					}
				}

				if (schema.TryGetProperty("additionalProperties", out var additional) && additional.ValueKind == JsonValueKind.Object)
				{
					for (var index = random.Next(3); index > 0; index--)
					{
						value["key" + index.ToString(CultureInfo.InvariantCulture)] = Value(additional, random);
					}
				}

				return value;
			default:
				throw new NotSupportedException($"The generator does not know the type '{typeName}'.");
		}
	}
}

public enum Colour
{
	Red,
	Green,
	Blue,
}

public sealed record Flat(string Name, int Count, bool Flag, decimal Amount, double Ratio, long Big, byte Small, short Signed);

public sealed record WithNullable(string? Note, int? Count, Colour? Colour, Guid Id, DateTimeOffset When, DateOnly? Day);

public sealed record WithEnums(Colour Colour, Colour[] Colours, List<Colour?> Maybe);

public sealed record Inner(string Sku, int Quantity, Leaf? Extra);

public sealed record Leaf(bool On, string? Label);

public sealed record Nested(Inner Inner, List<Inner> Items, Dictionary<string, int> Counts, IReadOnlyList<string> Tags, Leaf Sure, Leaf? Maybe, Dictionary<string, Colour> Shades);

public sealed record Renamed([property: JsonPropertyName("customer_id")] string CustomerId, int Count)
{
	[JsonIgnore]
	public string Ignored { get; init; } = string.Empty;
}

public sealed class RequiredInit
{
	public required string Must { get; init; }

	public required int MustCount { get; init; }

	public int Optional { get; init; }

	public string? OptionalNote { get; init; }

	public Colour OptionalColour { get; init; }
}

public sealed record Transfer(string FromAccount, string ToAccount, decimal Amount);

// No options: the strictness is the package's, not the context's.
[JsonSerializable(typeof(Flat))]
[JsonSerializable(typeof(WithNullable))]
[JsonSerializable(typeof(WithEnums))]
[JsonSerializable(typeof(Nested))]
[JsonSerializable(typeof(Renamed))]
[JsonSerializable(typeof(RequiredInit))]
[JsonSerializable(typeof(Transfer))]
internal sealed partial class PropertyJson : JsonSerializerContext;
