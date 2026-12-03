// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Dispatch.Features;

/// <summary>
/// The context feature that marks a dispatch as served from a cache, carrying the cached response. Set through
/// <see cref="MessageContextFeatureExtensions.SetCacheHit" />.
/// </summary>
/// <param name="response"> The cached response, or <see langword="null" /> for an action with none. </param>
internal sealed class CacheHitFeature(object? response)
{
	/// <summary> Gets the cached response. </summary>
	internal object? Response { get; } = response;
}
