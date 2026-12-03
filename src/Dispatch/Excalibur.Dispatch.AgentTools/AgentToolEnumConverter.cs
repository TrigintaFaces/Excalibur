// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.Json;
using System.Text.Json.Serialization;

namespace Excalibur.Dispatch.AgentTools;

/// <summary>
/// Reads and writes an enum by member name, exactly as declared. A number, a numeric string, a name in another
/// casing and a combination of names are all refused, so the reader accepts precisely the values the exported
/// schema lists.
/// </summary>
internal sealed class AgentToolEnumConverter<TEnum> : JsonConverter<TEnum>
	where TEnum : struct, Enum
{
	private static readonly string[] Names = Enum.GetNames<TEnum>();
	private static readonly TEnum[] Values = Enum.GetValues<TEnum>();

	public override TEnum Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
	{
		if (reader.TokenType == JsonTokenType.String)
		{
			var text = reader.GetString();
			var index = Array.IndexOf(Names, text);
			if (index >= 0)
			{
				return Values[index];
			}
		}

		throw new JsonException();
	}

	public override void Write(Utf8JsonWriter writer, TEnum value, JsonSerializerOptions options)
	{
		var index = Array.IndexOf(Values, value);
		if (index < 0)
		{
			// A value with no declared name has no representation the schema allows.
			throw new JsonException();
		}

		writer.WriteStringValue(Names[index]);
	}
}
