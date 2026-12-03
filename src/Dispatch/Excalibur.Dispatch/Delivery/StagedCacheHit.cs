// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Runtime.CompilerServices;

using Excalibur.Dispatch.Features;

namespace Excalibur.Dispatch.Delivery;

/// <summary>
/// Reads the cache hit a caller staged with <see cref="MessageContextFeatureExtensions.SetCacheHit" />: one typed context
/// feature carrying the cached response. A handler's response never travels this way; it travels on the result the
/// bus and every middleware return.
/// </summary>
internal static class StagedCacheHit
{
	/// <summary>Gets a value indicating whether the dispatch is marked as a cache hit.</summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal static bool IsCacheHit(IMessageContext context) => context.TryGetCacheHit(out _);

	/// <summary>Gets the staged response, or <see langword="null" /> when none is staged.</summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal static object? GetResult(IMessageContext context) =>
		context.TryGetCacheHit(out var response) ? response : null;
}
