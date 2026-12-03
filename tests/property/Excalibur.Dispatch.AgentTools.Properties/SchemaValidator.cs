// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.Json;

namespace Excalibur.Dispatch.AgentTools.Properties;

internal enum Verdict
{
	Invalid,
	Valid,

	/// <summary>Valid as far as a validator can tell, but a <c>format</c> string was not one of the known samples.</summary>
	ValidFormatUnchecked,
}

/// <summary>
/// A JSON Schema validator for exactly the keywords the exporter emits. It REFUSES a keyword it does not know:
/// a validator that skipped an unknown keyword would call every such document valid and the agreement property
/// could not fail on it.
/// </summary>
internal static class SchemaValidator
{
	private static readonly HashSet<string> Annotations = new(StringComparer.Ordinal) { "description", "$schema", "title", "default" };

	internal static Verdict Validate(JsonElement schema, JsonElement value)
	{
		var formatUnchecked = false;
		return !Check(schema, value, ref formatUnchecked) ? Verdict.Invalid
			: formatUnchecked ? Verdict.ValidFormatUnchecked
			: Verdict.Valid;
	}

	private static bool Check(JsonElement schema, JsonElement value, ref bool formatUnchecked)
	{
		if (schema.ValueKind == JsonValueKind.True)
		{
			return true;
		}

		if (schema.ValueKind == JsonValueKind.False)
		{
			return false;
		}

		foreach (var keyword in schema.EnumerateObject())
		{
			switch (keyword.Name)
			{
				case "type":
					if (!MatchesType(keyword.Value, value))
					{
						return false;
					}

					break;
				case "enum":
					if (!keyword.Value.EnumerateArray().Any(allowed => JsonElement.DeepEquals(allowed, value)))
					{
						return false;
					}

					break;
				case "minimum":
					if (value.ValueKind == JsonValueKind.Number && value.GetDecimal() < keyword.Value.GetDecimal())
					{
						return false;
					}

					break;
				case "maximum":
					if (value.ValueKind == JsonValueKind.Number && value.GetDecimal() > keyword.Value.GetDecimal())
					{
						return false;
					}

					break;
				case "required":
					if (value.ValueKind == JsonValueKind.Object
						&& keyword.Value.EnumerateArray().Any(name => !value.TryGetProperty(name.GetString()!, out _)))
					{
						return false;
					}

					break;
				case "properties":
					if (value.ValueKind == JsonValueKind.Object)
					{
						foreach (var property in keyword.Value.EnumerateObject())
						{
							if (value.TryGetProperty(property.Name, out var member) && !Check(property.Value, member, ref formatUnchecked))
							{
								return false;
							}
						}
					}

					break;
				case "additionalProperties":
					if (value.ValueKind == JsonValueKind.Object)
					{
						var declared = schema.TryGetProperty("properties", out var properties) ? properties : default;
						foreach (var member in value.EnumerateObject())
						{
							if (declared.ValueKind == JsonValueKind.Object && declared.TryGetProperty(member.Name, out _))
							{
								continue;
							}

							if (!Check(keyword.Value, member.Value, ref formatUnchecked))
							{
								return false;
							}
						}
					}

					break;
				case "items":
					if (value.ValueKind == JsonValueKind.Array)
					{
						foreach (var item in value.EnumerateArray())
						{
							if (!Check(keyword.Value, item, ref formatUnchecked))
							{
								return false;
							}
						}
					}

					break;
				case "format":
					if (value.ValueKind == JsonValueKind.String && !Samples.IsKnown(keyword.Value.GetString()!, value.GetString()!))
					{
						formatUnchecked = true;
					}

					break;
				default:
					if (!Annotations.Contains(keyword.Name))
					{
						throw new NotSupportedException($"The validator does not know the schema keyword '{keyword.Name}'.");
					}

					break;
			}
		}

		return true;
	}

	private static bool MatchesType(JsonElement type, JsonElement value) =>
		type.ValueKind == JsonValueKind.Array
			? type.EnumerateArray().Any(candidate => MatchesTypeName(candidate.GetString()!, value))
			: MatchesTypeName(type.GetString()!, value);

	private static bool MatchesTypeName(string type, JsonElement value) => type switch
	{
		"string" => value.ValueKind == JsonValueKind.String,
		"boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
		"null" => value.ValueKind == JsonValueKind.Null,
		"object" => value.ValueKind == JsonValueKind.Object,
		"array" => value.ValueKind == JsonValueKind.Array,
		"number" => value.ValueKind == JsonValueKind.Number,

		// STATED ONE-WAY LEAF. JSON Schema calls 1.0 and 1e2 integers; the reader refuses them for an integer
		// member. This validator takes the reader's side (digits only), so the property is asserted over
		// integers written as integers. The refusal of 1.0 is loud (invalid_arguments), never a wrong value.
		"integer" => value.ValueKind == JsonValueKind.Number && value.GetRawText().All(static c => c is '-' or (>= '0' and <= '9')),
		_ => throw new NotSupportedException($"The validator does not know the type '{type}'."),
	};
}

/// <summary>
/// Well-formed samples for each <c>format</c>. A validator does not assert <c>format</c>, so a string at a
/// formatted leaf is checked only when it is one of these.
/// </summary>
internal static class Samples
{
	private static readonly Dictionary<string, string[]> ByFormat = new(StringComparer.Ordinal)
	{
		["uuid"] = ["3f2504e0-4f89-11d3-9a0c-0305e82c3301", "00000000-0000-0000-0000-000000000000"],
		["date-time"] = ["2026-11-30T10:15:00+00:00", "2024-02-29T23:59:59.5-05:00"],
		["date"] = ["2026-11-30", "2024-02-29"],
	};

	internal static bool IsKnown(string format, string value) =>
		ByFormat.TryGetValue(format, out var samples) && Array.IndexOf(samples, value) >= 0;

	internal static string Pick(string format, Random random) =>
		ByFormat.TryGetValue(format, out var samples)
			? samples[random.Next(samples.Length)]
			: throw new NotSupportedException($"No samples for the format '{format}'.");
}
