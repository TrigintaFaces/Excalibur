// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Compliance.Encryption;

using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Compliance.Tests.Encryption;

/// <summary>
/// The encryption provider resolves the key-wrapping capability once, at construction. Behind a multi-region
/// provider that capability must follow the region in service, or a failover during a primary outage still
/// sends every wrap and unwrap to the unreachable primary.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Compliance")]
public sealed class MultiRegionWrappingFollowsTheActiveRegionShould
{
	private readonly IKeyManagementProvider _primary;
	private readonly IKeyManagementProvider _secondary;
	private readonly IKeyWrappingProvider _primaryWrapping;
	private readonly IKeyWrappingProvider _secondaryWrapping;

	public MultiRegionWrappingFollowsTheActiveRegionShould()
	{
		_primary = Region(out _primaryWrapping);
		_secondary = Region(out _secondaryWrapping);
	}

	/// <summary>After failover, a wrap resolved before the failover reaches the secondary region.</summary>
	[Fact]
	public async Task Route_a_wrap_to_the_secondary_after_failover()
	{
		await using var sut = Sut();
		var wrapping = (IKeyWrappingProvider)sut.GetService(typeof(IKeyWrappingProvider))!;

		await sut.ForceFailoverAsync("primary outage", CancellationToken.None);
		_ = await wrapping.WrapDataKeyAsync("k1", 1, [1, 2, 3], CancellationToken.None);

		A.CallTo(() => _secondaryWrapping.WrapDataKeyAsync("k1", 1, A<byte[]>._, A<CancellationToken>._))
			.MustHaveHappenedOnceExactly();
		A.CallTo(() => _primaryWrapping.WrapDataKeyAsync(A<string>._, A<int>._, A<byte[]>._, A<CancellationToken>._))
			.MustNotHaveHappened();
	}

	/// <summary>LIVENESS. Before failover the same capability serves from the primary.</summary>
	[Fact]
	public async Task Route_a_wrap_to_the_primary_before_failover()
	{
		await using var sut = Sut();
		var wrapping = (IKeyWrappingProvider)sut.GetService(typeof(IKeyWrappingProvider))!;

		_ = await wrapping.UnwrapDataKeyAsync("k1", 1, A.Dummy<WrappedDataKey>(), CancellationToken.None);

		A.CallTo(() => _primaryWrapping.UnwrapDataKeyAsync("k1", 1, A<WrappedDataKey>._, A<CancellationToken>._))
			.MustHaveHappenedOnceExactly();
	}

	/// <summary>
	/// Regions that cannot wrap leave the multi-region provider reporting no wrapping capability, so the
	/// encryption provider does not take a path no region can serve.
	/// </summary>
	[Fact]
	public async Task Report_no_wrapping_capability_when_no_region_can_wrap()
	{
		var plainPrimary = A.Fake<IKeyManagementProvider>(o => o.Implements<IKeyManagementAdmin>());
		var plainSecondary = A.Fake<IKeyManagementProvider>(o => o.Implements<IKeyManagementAdmin>());
		A.CallTo(() => plainPrimary.GetService(A<Type>._)).Returns(null);
		A.CallTo(() => plainSecondary.GetService(A<Type>._)).Returns(null);

		await using var sut = new MultiRegionKeyProvider(
			plainPrimary, plainSecondary, Options(), NullLogger<MultiRegionKeyProvider>.Instance, TimeProvider.System);

		sut.GetService(typeof(IKeyWrappingProvider)).ShouldBeNull();
	}

	private MultiRegionKeyProvider Sut() => new(
		_primary, _secondary, Options(), NullLogger<MultiRegionKeyProvider>.Instance, TimeProvider.System);

	private static MultiRegionOptions Options() => new()
	{
		Primary = new RegionConfiguration { RegionId = "us-east-1", Endpoint = new Uri("https://primary.example.com") },
		Secondary = new RegionConfiguration { RegionId = "us-west-2", Endpoint = new Uri("https://secondary.example.com") },
		RtoTarget = TimeSpan.FromMinutes(5),
		Failover = { HealthCheckInterval = TimeSpan.FromHours(1), EnableAutomaticFailover = false },
	};

	private static IKeyManagementProvider Region(out IKeyWrappingProvider wrapping)
	{
		var region = A.Fake<IKeyManagementProvider>(o => o.Implements<IKeyManagementAdmin>());
		var wrap = A.Fake<IKeyWrappingProvider>();
		A.CallTo(() => wrap.WrapDataKeyAsync(A<string>._, A<int>._, A<byte[]>._, A<CancellationToken>._))
			.Returns(Task.FromResult(A.Dummy<WrappedDataKey>()));
		A.CallTo(() => wrap.UnwrapDataKeyAsync(A<string>._, A<int>._, A<WrappedDataKey>._, A<CancellationToken>._))
			.Returns(Task.FromResult(new byte[] { 1 }));
		A.CallTo(() => region.GetService(typeof(IKeyWrappingProvider))).Returns(wrap);
		A.CallTo(() => ((IKeyManagementAdmin)region).ListKeysAsync(A<KeyStatus?>._, A<string?>._, A<CancellationToken>._))
			.Returns(Task.FromResult<IReadOnlyList<KeyMetadata>>([]));
		wrapping = wrap;
		return region;
	}
}
