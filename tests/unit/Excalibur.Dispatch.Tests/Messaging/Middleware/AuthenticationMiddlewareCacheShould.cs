// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Security.Claims;

using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.Middleware.Auth;
using Excalibur.Dispatch.Options.Middleware;
using Excalibur.Dispatch.Telemetry;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

using MessageResult = Excalibur.Dispatch.MessageResult;

namespace Excalibur.Dispatch.Tests.Messaging.Middleware;

/// <summary>
/// The authentication result cache: what it may hold, for how long, and how much of it.
/// </summary>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait("Component", "Dispatch.Core")]
public sealed class AuthenticationMiddlewareCacheShould
{
	private readonly IAuthenticationService _authService = A.Fake<IAuthenticationService>();
	private int _authentications;

	[Fact]
	public async Task NotServeFromCacheATokenWhoseOwnExpiryHasPassed()
	{
		// The token's own expiry is a minute behind the clock; the cache duration alone would keep it for five.
		ReturnPrincipalExpiringAt(DateTimeOffset.UtcNow.AddMinutes(-1));
		var sut = CreateSut(new AuthenticationOptions { CacheDuration = TimeSpan.FromMinutes(5) });

		await InvokeAsync(sut, "token-a");
		await InvokeAsync(sut, "token-a");

		_authentications.ShouldBe(2, "an entry must not outlive the token it was built from");
	}

	[Fact]
	public async Task NeverHoldMoreEntriesThanMaxCacheSize()
	{
		ReturnPrincipalExpiringAt(expiry: null);
		var sut = CreateSut(new AuthenticationOptions { MaxCacheSize = 8 });

		for (var i = 0; i < 40; i++)
		{
			await InvokeAsync(sut, $"token-{i}");
			CacheOf(sut).Count.ShouldBeLessThanOrEqualTo(8);
		}

		// Non-vacuity: the bound was reached, so the assertion above was exercised at the limit.
		CacheOf(sut).Count.ShouldBe(8);
	}

	[Fact]
	public async Task StillServeAValidTokenFromCache()
	{
		// Liveness: the arms above must not be satisfiable by never caching anything.
		ReturnPrincipalExpiringAt(DateTimeOffset.UtcNow.AddHours(1));
		var sut = CreateSut(new AuthenticationOptions());

		await InvokeAsync(sut, "token-a");
		await InvokeAsync(sut, "token-a");

		_authentications.ShouldBe(1);
	}

	[Fact]
	public async Task NotStoreTheRawToken()
	{
		const string Token = "raw-secret-token-value";
		ReturnPrincipalExpiringAt(expiry: null);
		var sut = CreateSut(new AuthenticationOptions());

		await InvokeAsync(sut, Token);

		var cache = CacheOf(sut);
		cache.Count.ShouldBe(1);
		foreach (var key in cache.Keys)
		{
			key.ShouldNotBeOfType<string>();
			string.Create(CultureInfo.InvariantCulture, $"{key}").ShouldNotContain(Token);
		}
	}

	[Fact]
	public async Task ExpireAtTheEarlierOfTheTokenExpiryAndTheCacheDurationOnTheInjectedClock()
	{
		// The token outlives nothing past minute two; the cache duration would allow five.
		var clock = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
		ReturnPrincipalExpiringAt(clock.GetUtcNow().AddMinutes(2));
		var sut = CreateSut(new AuthenticationOptions { CacheDuration = TimeSpan.FromMinutes(5) }, clock);

		await InvokeAsync(sut, "token-a");
		clock.Advance(TimeSpan.FromMinutes(1));
		await InvokeAsync(sut, "token-a");
		_authentications.ShouldBe(1, "inside both limits the entry is still served");

		clock.Advance(TimeSpan.FromMinutes(1));
		await InvokeAsync(sut, "token-a");
		_authentications.ShouldBe(2, "the token's own expiry comes before the cache duration");
	}

	[Fact]
	public async Task ExpireAtTheCacheDurationWhenTheTokenLivesLonger()
	{
		var clock = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
		ReturnPrincipalExpiringAt(clock.GetUtcNow().AddHours(1));
		var sut = CreateSut(new AuthenticationOptions { CacheDuration = TimeSpan.FromMinutes(5) }, clock);

		await InvokeAsync(sut, "token-a");
		clock.Advance(TimeSpan.FromMinutes(4));
		await InvokeAsync(sut, "token-a");
		_authentications.ShouldBe(1);

		clock.Advance(TimeSpan.FromMinutes(1));
		await InvokeAsync(sut, "token-a");
		_authentications.ShouldBe(2);
	}

	[Fact]
	public async Task NotCacheAPrincipalWhoseExpiryCannotBeRead()
	{
		_ = A.CallTo(() => _authService.AuthenticateBearerTokenAsync(A<string>._, A<CancellationToken>._))
			.ReturnsLazily(() =>
			{
				_authentications++;
				return Task.FromResult<ClaimsPrincipal?>(new ClaimsPrincipal(
					new ClaimsIdentity([new Claim("exp", "not-a-number")], "Bearer")));
			});
		var sut = CreateSut(new AuthenticationOptions());

		await InvokeAsync(sut, "token-a");
		await InvokeAsync(sut, "token-a");

		_authentications.ShouldBe(2);
	}

	[Fact]
	public async Task MakeRoomByDroppingExpiredEntriesBeforeLiveOnes()
	{
		var clock = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
		ReturnPrincipalExpiringAt(expiry: null);
		var sut = CreateSut(
			new AuthenticationOptions { MaxCacheSize = 2, CacheDuration = TimeSpan.FromMinutes(5) }, clock);

		await InvokeAsync(sut, "old");
		clock.Advance(TimeSpan.FromMinutes(4));
		await InvokeAsync(sut, "live");
		clock.Advance(TimeSpan.FromMinutes(2)); // "old" has expired, "live" has not
		await InvokeAsync(sut, "new");
		_authentications.ShouldBe(3);

		await InvokeAsync(sut, "live");
		_authentications.ShouldBe(3, "the live entry must survive the eviction that made room");
	}

	private static IDictionary CacheOf(AuthenticationMiddleware sut) =>
		(IDictionary)typeof(AuthenticationMiddleware)
			.GetField("_cache", BindingFlags.Instance | BindingFlags.NonPublic)!
			.GetValue(sut)!;

	private static async Task InvokeAsync(AuthenticationMiddleware sut, string token)
	{
		var context = new MessageContext();
		context.SetItem("Authorization", $"Bearer {token}");

		_ = await sut.InvokeAsync(
			A.Fake<IDispatchMessage>(),
			context,
			(_, _, _) => new ValueTask<IMessageResult>(MessageResult.Success()),
			CancellationToken.None);
	}

	private AuthenticationMiddleware CreateSut(AuthenticationOptions options, TimeProvider? clock = null) =>
		new(
			Microsoft.Extensions.Options.Options.Create(options),
			_authService,
			A.Fake<ITelemetrySanitizer>(),
			NullLogger<AuthenticationMiddleware>.Instance,
			clock);

	private void ReturnPrincipalExpiringAt(DateTimeOffset? expiry)
	{
		List<Claim> claims = [new Claim(ClaimTypes.Name, "user")];
		if (expiry is { } at)
		{
			claims.Add(new Claim("exp", at.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)));
		}

		_ = A.CallTo(() => _authService.AuthenticateBearerTokenAsync(A<string>._, A<CancellationToken>._))
			.ReturnsLazily(() =>
			{
				_authentications++;
				return Task.FromResult<ClaimsPrincipal?>(new ClaimsPrincipal(new ClaimsIdentity(claims, "Bearer")));
			});
	}
}
