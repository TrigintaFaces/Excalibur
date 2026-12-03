// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Globalization;
using System.Text.Json;

namespace Excalibur.Dispatch.Observability.Context;

/// <summary>
/// Renders a context value as diagnostic text without reflection-based serialization, so trace
/// enrichment and context snapshots run trimmed and under Native AOT.
/// </summary>
internal static class ContextValueText
{
	internal static string Format(object? value) => value switch
	{
		null => "null",
		string text => text,
		DateTime instant => instant.ToString("O", CultureInfo.InvariantCulture),
		DateTimeOffset instant => instant.ToString("O", CultureInfo.InvariantCulture),
		JsonElement element => element.GetRawText(),
		IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
		_ => value.ToString() ?? string.Empty,
	};
}
