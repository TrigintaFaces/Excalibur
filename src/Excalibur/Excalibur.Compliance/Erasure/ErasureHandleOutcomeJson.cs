// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.Json;
using System.Text.Json.Serialization;

namespace Excalibur.Compliance.Erasure;

/// <summary>
/// The stored form of a request's per-handle outcomes, shared by the SQL stores so both read and write one shape.
/// </summary>
/// <remarks>
/// The column is an append-only JSON array: each write appends one entry in the same statement that tests the
/// claim, and a read keeps the LAST entry per handle. Appending rather than replacing is what lets the write be
/// a single conditional UPDATE with no read before it.
/// </remarks>
internal static class ErasureHandleOutcomeJson
{
	/// <summary>Serializes one outcome as the JSON object a store appends.</summary>
	public static string Entry(ErasureHandleOutcome outcome)
	{
		ArgumentNullException.ThrowIfNull(outcome);
		ArgumentException.ThrowIfNullOrEmpty(outcome.KeyHandle);

		if (outcome.Disposition == ErasureHandleDisposition.NotDetermined)
		{
			throw new ArgumentException(
				"A handle outcome must state a disposition; NotDetermined is not one.", nameof(outcome));
		}

		return JsonSerializer.Serialize(
			new StoredHandleOutcome(outcome.KeyHandle, (int)outcome.Disposition, outcome.Detail),
			ErasureHandleOutcomeJsonContext.Default.StoredHandleOutcome);
	}

	/// <summary>Reads a stored array back, keeping the latest entry for each handle in first-recorded order.</summary>
	public static IReadOnlyList<ErasureHandleOutcome> Read(string? storedArray)
	{
		if (string.IsNullOrWhiteSpace(storedArray))
		{
			return [];
		}

		var entries = JsonSerializer.Deserialize(
			storedArray, ErasureHandleOutcomeJsonContext.Default.ListStoredHandleOutcome) ?? [];

		return Latest(entries.Select(static entry =>
			new ErasureHandleOutcome(entry.Handle, (ErasureHandleDisposition)entry.Disposition, entry.Detail)));
	}

	/// <summary>Collapses a sequence of recorded outcomes to the latest per handle, in first-recorded order.</summary>
	public static IReadOnlyList<ErasureHandleOutcome> Latest(IEnumerable<ErasureHandleOutcome> recorded)
	{
		var order = new List<string>();
		var latest = new Dictionary<string, ErasureHandleOutcome>(StringComparer.Ordinal);

		foreach (var outcome in recorded)
		{
			if (!latest.ContainsKey(outcome.KeyHandle))
			{
				order.Add(outcome.KeyHandle);
			}

			latest[outcome.KeyHandle] = outcome;
		}

		return [.. order.Select(handle => latest[handle])];
	}
}

/// <summary>One stored entry. Short property names because the array is appended to on every key.</summary>
internal sealed record StoredHandleOutcome(
	[property: JsonPropertyName("h")] string Handle,
	[property: JsonPropertyName("o")] int Disposition,
	[property: JsonPropertyName("d")] string? Detail);

[JsonSerializable(typeof(StoredHandleOutcome))]
[JsonSerializable(typeof(List<StoredHandleOutcome>))]
internal sealed partial class ErasureHandleOutcomeJsonContext : JsonSerializerContext;
