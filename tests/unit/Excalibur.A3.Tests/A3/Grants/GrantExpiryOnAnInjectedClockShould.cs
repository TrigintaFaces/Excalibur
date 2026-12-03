// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.A3.Authorization.Grants;
using Excalibur.Domain;

using Microsoft.Extensions.Time.Testing;

namespace Excalibur.A3.Tests.A3.Grants;

/// <summary>
/// Grant expiry is judged at an instant the caller supplies, and a stored grant that has expired since it was
/// issued still materializes so it can report itself expired.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "A3")]
[Collection("ApplicationContext")]
public sealed class GrantExpiryOnAnInjectedClockShould : IDisposable
{
	public GrantExpiryOnAnInjectedClockShould() =>
		ApplicationContext.Init(new Dictionary<string, string?> { ["ApplicationName"] = "TestApp" });

	public void Dispose() => ApplicationContext.Reset();

	private static readonly DateTimeOffset IssuedOn = new(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);

	[Fact]
	public void MaterializeAStoredGrantThatHasExpiredSinceItWasIssued()
	{
		// Issued with a one-day lifetime, years before the wall clock: valid when issued, expired now.
		var grant = new Grant("user-1", "User One", "tenant-1", "role", "admin", IssuedOn.AddDays(1), "admin", IssuedOn);

		grant.IsExpired(IssuedOn.AddDays(2)).ShouldBeTrue();
	}

	[Fact]
	public void ReportExpiry_OnlyOnceTheInjectedClockPassesIt()
	{
		var clock = new FakeTimeProvider(IssuedOn);
		var grant = new Grant("user-1", "User One", "tenant-1", "role", "admin", IssuedOn.AddHours(1), "admin", clock.GetUtcNow());

		grant.IsExpired(clock.GetUtcNow()).ShouldBeFalse("liveness: not yet expired");
		grant.IsActive(clock.GetUtcNow()).ShouldBeTrue();

		clock.Advance(TimeSpan.FromHours(2));

		grant.IsExpired(clock.GetUtcNow()).ShouldBeTrue("safety: expired on the injected clock");
		grant.IsActive(clock.GetUtcNow()).ShouldBeFalse();
	}

	[Fact]
	public void RefuseAnExpiryNotLaterThanTheIssueInstant()
	{
		_ = Should.Throw<ArgumentException>(
			() => new Grant("user-1", "User One", "tenant-1", "role", "admin", IssuedOn, "admin", IssuedOn));
	}
}
