// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.Json;

namespace Excalibur.Inbox.Postgres;

/// <summary>
/// Reads persisted metadata without reflection or coercing JSON values to CLR numeric types.
/// </summary>
internal static class PostgresInboxMetadataJson
{
	internal static IDictionary<string, object> Deserialize(string? json)
	{
		var metadata = new Dictionary<string, object>(StringComparer.Ordinal);
		if (string.IsNullOrEmpty(json))
		{
			return metadata;
		}

		using var document = JsonDocument.Parse(json);
		if (document.RootElement.ValueKind == JsonValueKind.Null)
		{
			return metadata;
		}

		if (document.RootElement.ValueKind != JsonValueKind.Object)
		{
			throw new JsonException("Inbox metadata must be a JSON object or null.");
		}

		foreach (var property in document.RootElement.EnumerateObject())
		{
			// Match object-dictionary deserialization: JSON null stays null, repeated keys use the
			// final value, and every retained element owns its data after the document is disposed.
			metadata[property.Name] = property.Value.ValueKind == JsonValueKind.Null ? null! : property.Value.Clone();
		}

		return metadata;
	}
}
