// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Security;

using Excalibur.Security;

using Microsoft.Extensions.Time.Testing;

namespace Excalibur.Dispatch.Security.Tests.Security.Configuration;

/// <summary>
/// The credential cache expires on the injected clock: a credential is served from the cache inside its five-minute
/// window and fetched from the store again once the clock passes it. RED while expiry reads the wall clock, because
/// advancing a fake clock then changes nothing.
/// </summary>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Security)]
public sealed class SecureCredentialProviderCacheExpiryShould
{
	[Fact]
	public async Task ServeFromTheCacheInsideTheWindowAndRefetchAfterItOnTheInjectedClock()
	{
		var clock = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
		var store = A.Fake<ICredentialStore>();
		A.CallTo(() => store.GetCredentialAsync("db:password", A<CancellationToken>._))
			.ReturnsLazily(() => Task.FromResult<SecureString?>(Secure("value")));
		using var sut = new SecureCredentialProvider(NullLogger<SecureCredentialProvider>.Instance, [store], clock);

		_ = await sut.GetCredentialAsync("db:password", CancellationToken.None);
		clock.Advance(TimeSpan.FromMinutes(4));
		_ = await sut.GetCredentialAsync("db:password", CancellationToken.None);

		// LIVENESS: still inside the window, so the cache served it.
		A.CallTo(() => store.GetCredentialAsync("db:password", A<CancellationToken>._)).MustHaveHappenedOnceExactly();

		clock.Advance(TimeSpan.FromMinutes(2));
		_ = await sut.GetCredentialAsync("db:password", CancellationToken.None);

		// SAFETY: past the window, so the store is asked again rather than serving an expired entry.
		A.CallTo(() => store.GetCredentialAsync("db:password", A<CancellationToken>._)).MustHaveHappenedTwiceExactly();
	}

	private static SecureString Secure(string value)
	{
		var secure = new SecureString();
		foreach (var c in value)
		{
			secure.AppendChar(c);
		}

		secure.MakeReadOnly();
		return secure;
	}
}
