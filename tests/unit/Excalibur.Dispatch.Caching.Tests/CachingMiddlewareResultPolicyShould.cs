// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

#pragma warning disable IL2026, IL3050 // Suppress for test - RequiresUnreferencedCode/RequiresDynamicCode

using System.Diagnostics.Metrics;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Caching;

using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

using Tests.Shared.Infrastructure;

using MsOptions = Microsoft.Extensions.Options.Options;

namespace Excalibur.Dispatch.Caching.Tests;

/// <summary>
/// A result cache policy decides whether a RESULT is stored, so it is asked once the handler has produced one.
/// These arms run against a real in-memory <see cref="HybridCache"/> and count handler executions: a policy
/// that depends on the result ("do not cache null") must leave caching working for every other result.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
[Trait("Feature", "Caching")]
public sealed class CachingMiddlewareResultPolicyShould
{
	/// <summary>
	/// LIVENESS. RED input: asking the policy about a null result BEFORE the handler runs and treating its "no"
	/// as "never use the cache for this message", which turns the natural null guard into a silent 0% hit rate.
	/// </summary>
	[Theory]
	[InlineData(Path.Interface, Scope.Global)]
	[InlineData(Path.Interface, Scope.Message)]
	[InlineData(Path.Attribute, Scope.Global)]
	[InlineData(Path.Attribute, Scope.Message)]
	public async Task ServeTheSecondRequestFromCacheUnderANullGuardPolicy(Path path, Scope scope)
	{
		using var fixture = new Fixture(scope, static result => result is not null);

		(await fixture.RunTwiceAsync(path, "value")).ShouldBe(1,
			"a policy that refuses only null results must not disable caching for the message");
	}

	/// <summary>SAFETY: the same policy still keeps a null result out of the cache.</summary>
	[Theory]
	[InlineData(Path.Interface, Scope.Global)]
	[InlineData(Path.Attribute, Scope.Message)]
	public async Task NotCacheTheResultTheNullGuardRefuses(Path path, Scope scope)
	{
		using var fixture = new Fixture(scope, static result => result is not null);

		(await fixture.RunTwiceAsync(path, null)).ShouldBe(2);
	}

	/// <summary>SAFETY: a policy that refuses every result caches nothing, so every request reaches the handler.</summary>
	[Theory]
	[InlineData(Path.Interface, Scope.Global)]
	[InlineData(Path.Interface, Scope.Message)]
	[InlineData(Path.Attribute, Scope.Global)]
	[InlineData(Path.Attribute, Scope.Message)]
	public async Task CacheNothingUnderAPolicyThatRefusesEveryResult(Path path, Scope scope)
	{
		using var fixture = new Fixture(scope, static _ => false);

		(await fixture.RunTwiceAsync(path, "value")).ShouldBe(2);
	}

	/// <summary>
	/// One class may implement both policy contracts. RED input: finding the method to call by NAME on the
	/// concrete type, which is ambiguous for such a class and fails the dispatch.
	/// </summary>
	[Theory]
	[InlineData(Path.Interface)]
	[InlineData(Path.Attribute)]
	public async Task AcceptAMessagePolicyThatAlsoImplementsTheGlobalContract(Path path)
	{
		using var fixture = new Fixture(Scope.MessageAndGlobalInOneClass, static result => result is not null);

		(await fixture.RunTwiceAsync(path, "value")).ShouldBe(1);
	}

	public enum Path { Interface, Attribute }

	public enum Scope { Global, Message, MessageAndGlobalInOneClass }

	private sealed class Fixture : IDisposable
	{
		private readonly ServiceProvider _services;
		private readonly CachingMiddleware _middleware;

		internal Fixture(Scope scope, Func<object?, bool> decide)
		{
			var services = new ServiceCollection();
			_ = services.AddLogging();
			_ = services.AddMetrics();
			_ = services.AddHybridCache().AddSerializer<CachedValue, CachedValueHybridCacheSerializer>();
			if (scope == Scope.Message)
			{
				_ = services.AddSingleton<IResultCachePolicy<InterfaceQuery>>(new MessagePolicy<InterfaceQuery>(decide));
				_ = services.AddSingleton<IResultCachePolicy<AttributeQuery>>(new MessagePolicy<AttributeQuery>(decide));
			}
			else if (scope == Scope.MessageAndGlobalInOneClass)
			{
				_ = services.AddSingleton<IResultCachePolicy<InterfaceQuery>>(new BothPolicy<InterfaceQuery>(decide));
				_ = services.AddSingleton<IResultCachePolicy<AttributeQuery>>(new BothPolicy<AttributeQuery>(decide));
			}

			_services = services.BuildServiceProvider();
			var keyBuilder = A.Fake<ICacheKeyBuilder>();
			A.CallTo(() => keyBuilder.CreateKey(A<IDispatchAction>._, A<IMessageContext>._)).Returns("result-policy-key");
			_middleware = new CachingMiddleware(
				_services.GetRequiredService<IMeterFactory>(),
				_services.GetRequiredService<HybridCache>(),
				keyBuilder,
				_services,
				MsOptions.Create(new CacheOptions
				{
					Enabled = true,
					GlobalPolicy = scope == Scope.Global ? new GlobalPolicy(decide) : null,
					// Generous for the same reason as CachingMiddlewareCacheDecisionShould: a timeout falls open
					// and would be read here as a miss.
					Behavior = { CacheTimeout = TestTimeouts.Scale(TimeSpan.FromSeconds(30)) },
				}),
				NullLogger<CachingMiddleware>.Instance);
		}

		internal async Task<int> RunTwiceAsync(Path path, string? result)
		{
			IDispatchMessage message = path == Path.Interface ? new InterfaceQuery() : new AttributeQuery();
			var calls = 0;
			DispatchRequestDelegate next = (_, _, _) =>
			{
				calls++;
				return new ValueTask<IMessageResult>(MessageResult.Success<string>(result!));
			};

			_ = await _middleware.InvokeAsync(message, NewContext(), next, CancellationToken.None);
			_ = await _middleware.InvokeAsync(message, NewContext(), next, CancellationToken.None);
			return calls;
		}

		public void Dispose() => _services.Dispose();

		private static IMessageContext NewContext()
		{
			var context = A.Fake<IMessageContext>();
			A.CallTo(() => context.Items).Returns(new Dictionary<string, object>());
			return context;
		}
	}

	private sealed class GlobalPolicy(Func<object?, bool> decide) : IResultCachePolicy
	{
		public bool ShouldCache(IDispatchMessage message, object? result) => decide(result);
	}

	private sealed class MessagePolicy<TMessage>(Func<object?, bool> decide) : IResultCachePolicy<TMessage>
		where TMessage : IDispatchMessage
	{
		public bool ShouldCache(TMessage message, object? result) => decide(result);
	}

	private sealed class BothPolicy<TMessage>(Func<object?, bool> decide) : IResultCachePolicy, IResultCachePolicy<TMessage>
		where TMessage : IDispatchMessage
	{
		public bool ShouldCache(IDispatchMessage message, object? result) => decide(result);

		public bool ShouldCache(TMessage message, object? result) => decide(result);
	}

	private sealed class InterfaceQuery : ICacheable<string>
	{
		public int ExpirationSeconds => 120;
		public string GetCacheKey() => "result-policy-interface";
		public bool ShouldCache(object? result) => true;
	}

	[CacheResult(ExpirationSeconds = 120)]
	private sealed class AttributeQuery : IDispatchAction<string>;
}

#pragma warning restore IL2026, IL3050
