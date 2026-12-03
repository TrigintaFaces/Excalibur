// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Caching;

using Shouldly;

using Xunit;

namespace Excalibur.Dispatch.Caching.Tests;

/// <summary>
/// A missing tenant or user is folded into the key as a reserved segment that no real identifier can
/// encode to, so an untenanted (or anonymous) call never shares an entry with a tenant (or user) whose
/// identifier happens to read like a default.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
[Trait("Feature", "Caching")]
public sealed class CacheKeyMissingIdentityShould
{
	private readonly DefaultCacheKeyBuilder _keyBuilder = new(new DispatchJsonSerializer());

	[Theory]
	[InlineData("global")]
	[InlineData("%")]
	[InlineData("__untenanted__")]
	public void NotShareAnEntryBetweenAnUntenantedCallAndAnyRealTenant(string tenant)
	{
		_keyBuilder.CreateKey("orders:1", tenantId: null, userId: "u")
			.ShouldNotBe(_keyBuilder.CreateKey("orders:1", tenant, "u"));
	}

	[Theory]
	[InlineData("anonymous")]
	[InlineData("%")]
	public void NotShareAnEntryBetweenAnAnonymousCallAndAnyRealUser(string user)
	{
		_keyBuilder.CreateKey("orders:1", "t", userId: null)
			.ShouldNotBe(_keyBuilder.CreateKey("orders:1", "t", user));
	}

	[Fact]
	public void StillShareAnEntryBetweenTwoUntenantedAnonymousCalls()
	{
		_keyBuilder.CreateKey("orders:1", null, null)
			.ShouldBe(_keyBuilder.CreateKey("orders:1", null, null));
	}

	[Fact]
	public void NotShareAnEntryBetweenTwoTenants()
	{
		_keyBuilder.CreateKey("orders:1", "tenant-a", "u")
			.ShouldNotBe(_keyBuilder.CreateKey("orders:1", "tenant-b", "u"));
	}
}
