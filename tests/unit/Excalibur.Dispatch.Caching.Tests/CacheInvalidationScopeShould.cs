// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

#pragma warning disable IL2026, IL3050 // Suppress for test - RequiresUnreferencedCode/RequiresDynamicCode

using Excalibur.Dispatch;
using Excalibur.Dispatch.Features;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Excalibur.Dispatch.Caching.Tests;

/// <summary>
/// The scope of each invalidation mechanism, as documented. A stored entry's key folds in the tenant AND the
/// user that read it, so a logical key names one entry per reader. A direct key invalidation is folded the
/// same way with the INVALIDATING dispatch's identity, so it reaches that one reader's entry. Tags carry no
/// identity and reach every entry that declared them, which makes a tag the mechanism for "this data changed
/// for everyone".
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Caching")]
public sealed class CacheInvalidationScopeShould : IAsyncDisposable
{
	private const string OrderKey = "order:42";

	private readonly FakeTimeProvider _clock = new();
	private readonly ServiceProvider _provider;
	private string _source = "v1";
	private int _executions;

	public CacheInvalidationScopeShould()
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddMetrics();
		_ = services.AddDistributedMemoryCache();
		_ = services.AddSingleton<TimeProvider>(_clock);
		_ = services.AddDispatchCaching(options =>
		{
			options.Enabled = true;
			options.CacheMode = CacheMode.Hybrid;
			options.TagStampRefreshInterval = TimeSpan.FromSeconds(5);
		});
		_provider = services.BuildServiceProvider();
	}

	public ValueTask DisposeAsync() => _provider.DisposeAsync();

	[Fact]
	public async Task Reach_every_users_entry_when_invalidating_by_tag()
	{
		await WarmBothUsersAsync();

		await InvalidateAsync(new InvalidateOrder(byTag: true), user: "bob");

		(await ReadAsync("alice")).ShouldBe("v2", "a tag invalidation must reach an entry another user stored");
		(await ReadAsync("bob")).ShouldBe("v2");
		_executions.ShouldBe(4);
	}

	[Fact]
	public async Task Reach_only_the_invalidating_users_entry_when_invalidating_by_key()
	{
		await WarmBothUsersAsync();

		await InvalidateAsync(new InvalidateOrder(byTag: false), user: "bob");

		(await ReadAsync("bob")).ShouldBe("v2", "a key invalidation must reach the invalidating user's own entry");
		(await ReadAsync("alice")).ShouldBe(
			"v1",
			"a key invalidation is folded with the invalidating user's identity and is documented to reach only that "
			+ "user's entry; reaching every user's entry is what a tag is for");
		_executions.ShouldBe(3);
	}

	private async Task WarmBothUsersAsync()
	{
		(await ReadAsync("alice")).ShouldBe("v1");
		(await ReadAsync("bob")).ShouldBe("v1");
		(await ReadAsync("alice")).ShouldBe("v1");
		_executions.ShouldBe(2, "control: each user's second read must be served from the cache");
		_source = "v2";
	}

	private async Task<object?> ReadAsync(string user)
	{
		var result = await _provider.GetRequiredService<CachingMiddleware>().InvokeAsync(
			new OrderQuery(),
			ContextFor(user),
			(_, _, _) =>
			{
				_executions++;
				return new ValueTask<IMessageResult>(MessageResult.Success(_source));
			},
			CancellationToken.None);
		return result.UntypedReturnValue;
	}

	private async Task InvalidateAsync(IDispatchMessage message, string user)
	{
		_ = await _provider.GetRequiredService<CacheInvalidationMiddleware>().InvokeAsync(
			message,
			ContextFor(user),
			static (_, _, _) => new ValueTask<IMessageResult>(MessageResult.Success()),
			CancellationToken.None);
		_clock.Advance(TimeSpan.FromSeconds(6));
	}

	private static IMessageContext ContextFor(string user)
	{
		var context = A.Fake<IMessageContext>();
		A.CallTo(() => context.Items).Returns(new Dictionary<string, object>());
		A.CallTo(() => context.Features).Returns(new Dictionary<Type, object>
		{
			[typeof(IMessageIdentityFeature)] = new MessageIdentityFeature { TenantId = "tenant-1", UserId = user },
		});
		return context;
	}

	private sealed class OrderQuery : ICacheable<string>
	{
		public int ExpirationSeconds => 300;

		public string GetCacheKey() => OrderKey;

		public string[] GetCacheTags() => [OrderKey];

		public bool ShouldCache(object? result) => true;
	}

	private sealed class InvalidateOrder(bool byTag) : ICacheInvalidator, IDispatchAction
	{
		public IEnumerable<string> GetCacheTagsToInvalidate() => byTag ? [OrderKey] : [];

		public IEnumerable<string> GetCacheKeysToInvalidate() => byTag ? [] : [OrderKey];
	}
}
