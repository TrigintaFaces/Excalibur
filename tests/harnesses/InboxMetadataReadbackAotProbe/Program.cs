// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Runtime.CompilerServices;
using System.Text.Json;

using Excalibur.Inbox.Oracle;
using Excalibur.Inbox.Postgres;
using Excalibur.Inbox.SqlServer;

var checks = 0;
Check(!RuntimeFeature.IsDynamicCodeSupported, "the probe must execute as a native binary");
Check(!JsonSerializer.IsReflectionEnabledByDefault, "reflection-based JSON must remain disabled");

RunReader("SQL Server", SqlServerInboxMetadataJson.Deserialize);
RunReader("Oracle", OracleInboxMetadataJson.Deserialize);
RunReader("PostgreSQL", PostgresInboxMetadataJson.Deserialize);

Console.WriteLine($"PASS: {checks} native inbox metadata readback checks across three production readers");
return 0;

void RunReader(string provider, Func<string?, IDictionary<string, object>> read)
{
	const string Json = """
		{"Text":"snow 雪, quote \", newline \n","Flag":true,"None":null,"Large":9007199254740993,"Precise":1234567890.1234567890123456789,"Array":[1,null,{"name":"nested"}],"Object":{"empty":[],"fraction":0.125},"EmptyArray":[],"EmptyObject":{},"A\u0062c":"escaped key"}
		""";

	// Every observation occurs after the production reader returns. JsonDocument-backed readers
	// have disposed their document by this point, so retaining an unowned element fails here.
	var metadata = read(Json);
	Check(metadata.Count == 10, $"{provider}: preserve every metadata key");
	Check(Element("Text").GetString() == "snow 雪, quote \", newline \n", $"{provider}: Unicode and escaped string content");
	Check(Element("Flag").GetBoolean(), $"{provider}: boolean value");
	Check(metadata.ContainsKey("None") && metadata["None"] is null, $"{provider}: preserve an explicit null value");
	Check(Element("Large").GetInt64() == 9007199254740993L, $"{provider}: integer above double precision");
	Check(Element("Precise").GetDecimal() == 1234567890.1234567890123456789m, $"{provider}: decimal precision");
	var array = Element("Array");
	Check(array.ValueKind == JsonValueKind.Array && array.GetArrayLength() == 3, $"{provider}: nested array shape");
	Check(array[0].GetInt32() == 1 && array[1].ValueKind == JsonValueKind.Null, $"{provider}: nested scalar and null values");
	Check(array[2].GetProperty("name").GetString() == "nested", $"{provider}: nested object lifetime");
	var nested = Element("Object");
	Check(nested.GetProperty("empty").ValueKind == JsonValueKind.Array
		&& nested.GetProperty("empty").GetArrayLength() == 0, $"{provider}: nested empty array");
	Check(nested.GetProperty("fraction").GetDecimal() == 0.125m, $"{provider}: nested number");
	Check(Element("EmptyArray").ValueKind == JsonValueKind.Array
		&& Element("EmptyArray").GetArrayLength() == 0, $"{provider}: empty array remains an array");
	Check(Element("EmptyObject").ValueKind == JsonValueKind.Object
		&& !Element("EmptyObject").EnumerateObject().MoveNext(), $"{provider}: empty object remains an object");
	Check(Element("Abc").GetString() == "escaped key", $"{provider}: decoded property name");

	foreach (var empty in new string?[] { null, string.Empty, "null", "{}" })
	{
		Check(read(empty).Count == 0, $"{provider}: empty metadata representation");
	}

	var duplicate = read("""{"Key":1,"Key":2,"key":3}""");
	Check(duplicate.Count == 2, $"{provider}: preserve case-distinct keys");
	Check(duplicate["Key"] is JsonElement last && last.GetInt32() == 2, $"{provider}: last duplicate property wins");
	Check(duplicate["key"] is JsonElement other && other.GetInt32() == 3, $"{provider}: ordinal dictionary lookup");

	foreach (var malformed in new[] { " ", "{", "[]", "\"text\"", "42", "true", "{\"broken\":}" })
	{
		var refused = false;
		try
		{
			_ = read(malformed);
		}
		catch (JsonException)
		{
			refused = true;
		}

		Check(refused, $"{provider}: malformed or non-object metadata must throw JsonException");
	}

	JsonElement Element(string key)
	{
		if (!metadata.TryGetValue(key, out var value) || value is not JsonElement element)
		{
			throw new InvalidOperationException($"{provider}: metadata '{key}' must retain its JSON value");
		}

		return element;
	}
}

void Check(bool condition, string assertion)
{
	if (!condition)
	{
		throw new InvalidOperationException(assertion);
	}

	checks++;
}
