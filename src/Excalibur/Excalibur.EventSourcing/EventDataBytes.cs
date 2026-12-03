// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Runtime.InteropServices;

namespace Excalibur.EventSourcing;

/// <summary>
/// Hands an <see cref="EventData"/> payload to a driver that takes a byte array, without copying when the
/// memory already spans a whole array, which is what <see cref="EventDataEncoder"/> produces.
/// </summary>
internal static class EventDataBytes
{
	internal static byte[] Of(ReadOnlyMemory<byte> data) =>
		MemoryMarshal.TryGetArray(data, out var segment)
		&& segment.Array is { } array
		&& segment.Offset == 0
		&& segment.Count == array.Length
			? array
			: data.ToArray();

	internal static byte[]? Of(ReadOnlyMemory<byte>? data) => data is { } bytes ? Of(bytes) : null;
}
