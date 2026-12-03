// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Caching;
using Excalibur.Dispatch.Messaging;

using Shouldly;

using Xunit;

namespace Excalibur.Dispatch.Caching.Tests;

/// <summary>
/// Where reflection-based serialization is unavailable (Native AOT, trimmed), the key builder takes no reflection
/// path: an <see cref="ICacheable"/> action is still keyed from its declared key, and any other action is not cached.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
[Trait("Feature", "Caching")]
public sealed class CacheKeyAotDefaultShould
{
	[Fact]
	public void NotDeriveAKeyByReflection_WhenReflectionSerializationIsUnavailable()
	{
		var sut = new DefaultCacheKeyBuilder(new DispatchJsonSerializer()) { ReflectionDerivedKeysEnabled = false };

		sut.CreateKey(new PlainQuery { Id = 1 }, DispatchContextInitializer.CreateDefaultContext()).ShouldBeNull();
	}

	[Fact]
	public void StillKeyADeclaredCacheableAction_WhenReflectionSerializationIsUnavailable()
	{
		var sut = new DefaultCacheKeyBuilder(new DispatchJsonSerializer()) { ReflectionDerivedKeysEnabled = false };

		sut.CreateKey(new DeclaredQuery(), DispatchContextInitializer.CreateDefaultContext()).ShouldNotBeNull();
	}

	[Fact]
	public void DeriveAKeyByReflection_WhenTheRuntimeSupportsIt()
	{
		// The JIT test host supports dynamic code and STJ reflection, so the default instance keeps the serialized key.
		DefaultCacheKeyBuilder.ReflectionDerivedKeysSupported.ShouldBeTrue();
		var sut = new DefaultCacheKeyBuilder(new DispatchJsonSerializer());

		sut.CreateKey(new PlainQuery { Id = 1 }, DispatchContextInitializer.CreateDefaultContext()).ShouldNotBeNull();
	}

	internal sealed class PlainQuery : IDispatchAction<int>
	{
		public int Id { get; init; }
	}

	internal sealed class DeclaredQuery : IDispatchAction<int>, ICacheable<int>
	{
		public string GetCacheKey() => "declared:1";
	}
}
