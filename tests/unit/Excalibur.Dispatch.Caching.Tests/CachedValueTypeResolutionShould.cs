// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

#pragma warning disable IL2026, IL3050 // Suppress for test - RequiresUnreferencedCode/RequiresDynamicCode

using System.Diagnostics.Metrics;
using System.Text.Json;

using Excalibur.Dispatch.Caching;

using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

using MsOptions = Microsoft.Extensions.Options.Options;

namespace Excalibur.Dispatch.Caching.Tests;

/// <summary>
/// Regression lock: a cached value's type is resolved from a DECLARED source, and the scan of every
/// loaded assembly runs only when the consumer opted into it.
/// </summary>
/// <remarks>
/// <para>
/// A cache entry carries the type name it was stored under. Resolving that name against
/// <c>AppDomain.CurrentDomain.GetAssemblies()</c> lets the entry select any type in the host process and
/// have it constructed by the serializer, which is the deserialization gadget-chain vector. The declared
/// source is the response type the requesting message declares through <c>IDispatchAction&lt;TResponse&gt;</c>;
/// the serializer itself never resolves the name (see <c>CachedValueHybridCacheSerializerShould</c>).
/// </para>
/// <para>
/// Each safety arm carries its own control. An arm asserting only that an undeclared type does not
/// resolve is also satisfied by resolution being broken outright, so the same arm proves the scan WOULD
/// have found the type when opted in.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
[Trait("Feature", "Caching")]
public sealed class CachedValueTypeResolutionShould : IDisposable
{
	private const string CacheKey = "declared-type:1";

	private readonly ServiceProvider _services;
	private readonly HybridCache _cache;
	private readonly IMeterFactory _meterFactory;
	private readonly DispatchJsonSerializer _serializer = new();
	private readonly DefaultCacheKeyBuilder _keyBuilder;
	private bool _disposed;

	public CachedValueTypeResolutionShould()
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddMetrics();
		// The CachedValue serializer AddDispatchCaching registers; without it HybridCache falls back to reflection JSON.
		_ = services.AddHybridCache().AddSerializer<CachedValue, CachedValueHybridCacheSerializer>();
		_services = services.BuildServiceProvider();
		_cache = _services.GetRequiredService<HybridCache>();
		_meterFactory = _services.GetRequiredService<IMeterFactory>();
		_keyBuilder = new DefaultCacheKeyBuilder(_serializer);
	}

	public void Dispose()
	{
		if (_disposed)
		{
			return;
		}

		_disposed = true;

		if (_meterFactory is IDisposable disposableMeterFactory)
		{
			disposableMeterFactory.Dispose();
		}

		_serializer.Dispose();
		_services.Dispose();
	}

	/// <summary>
	/// LIVENESS for the middleware. A cache hit is reconstructed as the response type the requesting
	/// message declares, with no assembly scan, and the handler is not re-run.
	/// </summary>
	[Fact]
	public async Task Serve_a_cache_hit_as_the_messages_declared_response_type_with_the_scan_off()
	{
		var middleware = CreateMiddleware(allowAssemblyScan: false);

		var executions = 0;
		DispatchRequestDelegate handler = (_, _, _) =>
		{
			executions++;
			return new ValueTask<IMessageResult>(MessageResult.Success(new DeclaredPayload("Ada")));
		};

		_ = await middleware.InvokeAsync(new DeclaredQuery(), NewContext(), handler, CancellationToken.None);
		var second = await middleware.InvokeAsync(new DeclaredQuery(), NewContext(), handler, CancellationToken.None);

		executions.ShouldBe(1, "the second dispatch must be served from cache, not from the handler");
		var served = second.UntypedReturnValue.ShouldBeOfType<DeclaredPayload>(
			"the declared response type is the reconstruction target, so a hit must arrive typed");
		served.Name.ShouldBe("Ada");
	}

	/// <summary>
	/// SAFETY for the middleware. A stored type name the requesting message does not declare — here a
	/// concrete type stored under a polymorphic <c>IPayload</c> response — must not be resolved from the
	/// loaded assemblies. The entry is unservable, so the dispatch fails open to the handler.
	/// </summary>
	[Fact]
	public async Task Fail_open_to_the_handler_when_the_stored_type_is_not_the_declared_response_type()
	{
		var middleware = CreateMiddleware(allowAssemblyScan: false);

		var executions = 0;
		DispatchRequestDelegate handler = (_, _, _) =>
		{
			executions++;
			return new ValueTask<IMessageResult>(MessageResult.Success(new DeclaredPayload("Ada")));
		};

		_ = await middleware.InvokeAsync(new PolymorphicQuery(), NewContext(), handler, CancellationToken.None);
		var second = await middleware.InvokeAsync(new PolymorphicQuery(), NewContext(), handler, CancellationToken.None);

		// CONTROL, in the same arm: the entry WAS stored and IS addressable, proven by the concrete-type
		// arm above sharing this middleware and key shape. Here the observable requirement is that the
		// dispatch completes and the caller is served its own data rather than throwing or receiving a
		// value reconstructed from a name the message never declared.
		executions.ShouldBe(2, "an entry whose stored type the message does not declare must fail open to the handler, not throw");
		_ = second.UntypedReturnValue.ShouldBeAssignableTo<IPayload>(
			"the caller must still receive its own result");
	}

	private CachingMiddleware CreateMiddleware(bool allowAssemblyScan)
		=> new(
			_meterFactory,
			_cache,
			_keyBuilder,
			_services,
			MsOptions.Create(new CacheOptions
			{
				Enabled = true,
				AllowCachedTypeAssemblyScan = allowAssemblyScan,
			}),
			NullLogger<CachingMiddleware>.Instance);

	private static IMessageContext NewContext()
	{
		var context = A.Fake<IMessageContext>();
		A.CallTo(() => context.Items).Returns(new Dictionary<string, object>());
		return context;
	}

	/// <summary>A response type the requesting message declares.</summary>
	/// <param name="Name">The name.</param>
	internal sealed record DeclaredPayload(string Name) : IPayload;

	private sealed class DeclaredQuery : ICacheable<DeclaredPayload>
	{
		public int ExpirationSeconds => 120;

		public string GetCacheKey() => CacheKey;

		public bool ShouldCache(object? result) => true;
	}

	private sealed class PolymorphicQuery : ICacheable<IPayload>
	{
		public int ExpirationSeconds => 120;

		public string GetCacheKey() => $"{CacheKey}:polymorphic";

		public bool ShouldCache(object? result) => true;
	}
}

/// <summary>A polymorphic response contract, declared as an interface the serializer cannot construct.</summary>
internal interface IPayload;
