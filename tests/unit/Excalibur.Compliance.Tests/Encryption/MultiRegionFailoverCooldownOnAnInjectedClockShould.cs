// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Compliance;
using Excalibur.Compliance.Encryption;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Excalibur.Compliance.Tests.Encryption;

/// <summary>
/// The failover cooldown (<see cref="MultiRegionOptions.RtoTarget"/>) is measured on the injected clock: a second
/// failover inside the window is refused and one after it is admitted. RED while the cooldown reads the wall clock,
/// because advancing the fake clock then never ends the window.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Compliance")]
public sealed class MultiRegionFailoverCooldownOnAnInjectedClockShould
{
	[Fact]
	public async Task RefuseASecondFailoverInsideTheCooldownAndAdmitItAfter()
	{
		var clock = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
		var primary = A.Fake<IKeyManagementProvider>(o => o.Implements<IKeyManagementAdmin>());
		var secondary = A.Fake<IKeyManagementProvider>(o => o.Implements<IKeyManagementAdmin>());
		foreach (var region in new[] { primary, secondary })
		{
			A.CallTo(() => ((IKeyManagementAdmin)region).ListKeysAsync(A<KeyStatus?>._, A<string?>._, A<CancellationToken>._))
				.Returns(Task.FromResult<IReadOnlyList<KeyMetadata>>([]));
		}

		var options = new MultiRegionOptions
		{
			Primary = new RegionConfiguration { RegionId = "us-east-1", Endpoint = new Uri("https://primary.example.com") },
			Secondary = new RegionConfiguration { RegionId = "us-west-2", Endpoint = new Uri("https://secondary.example.com") },
			RtoTarget = TimeSpan.FromMinutes(5),
			Failover = { HealthCheckInterval = TimeSpan.FromHours(1), EnableAutomaticFailover = false },
		};
		await using var sut = new MultiRegionKeyProvider(primary, secondary, options, NullLogger<MultiRegionKeyProvider>.Instance, clock);

		await sut.ForceFailoverAsync("first", CancellationToken.None);
		await sut.FailbackToPrimaryAsync("recovered", CancellationToken.None);

		// SAFETY: inside the cooldown.
		clock.Advance(TimeSpan.FromMinutes(4));
		(await Should.ThrowAsync<InvalidOperationException>(() => sut.ForceFailoverAsync("too soon", CancellationToken.None)))
			.Message.ShouldContain("cooldown");

		// LIVENESS: after the cooldown.
		clock.Advance(TimeSpan.FromMinutes(2));
		await sut.ForceFailoverAsync("after cooldown", CancellationToken.None);
		sut.IsInFailoverMode.ShouldBeTrue();
	}
}
