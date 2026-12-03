// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Dispatch.Caching;

/// <summary>
/// Message contract used to trigger cache invalidation.
/// </summary>
public interface ICacheInvalidator : IDispatchMessage
{
	/// <summary>
	/// Gets a list of cache tags that should be invalidated when this message is handled.
	/// </summary>
	/// <returns>A list of cache tags that should be invalidated when this message is handled.</returns>
	IEnumerable<string> GetCacheTagsToInvalidate();

	/// <summary>
	/// Gets a list of exact cache keys to invalidate.
	/// </summary>
	/// <returns>A list of exact cache keys to invalidate.</returns>
	/// <remarks>
	/// A stored entry's key combines the logical key with the tenant and user of the dispatch that read it, so one
	/// logical key names one entry per reader. Each key returned here is combined with the tenant and user of the
	/// INVALIDATING dispatch, so it removes that reader's entry only. To invalidate data for every user, tag the
	/// cached entries and return the tag from <see cref="GetCacheTagsToInvalidate"/>.
	/// </remarks>
	IEnumerable<string> GetCacheKeysToInvalidate();
}
