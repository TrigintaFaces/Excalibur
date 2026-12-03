// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Caching;

using Microsoft.Extensions.Caching.Hybrid;

namespace Excalibur.Dispatch.Middleware.Tests.Caching;

/// <summary>
/// Shared arrangement for the arms that prove what a consumer observes when a result cache policy refuses a
/// result: nothing is stored, so the next identical request runs the handler again. A faked
/// <see cref="HybridCache"/> cannot show that, so these run against the real in-memory one.
/// </summary>
internal static class RefusedResultProbe
{
	/// <summary>Builds a provider holding a real in-memory <see cref="HybridCache"/> that can store a <see cref="CachedValue"/>.</summary>
	internal static ServiceProvider CreateRealCacheProvider(Action<IServiceCollection>? configure = null)
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddHybridCache().AddSerializer<CachedValue, CachedValueHybridCacheSerializer>();
		configure?.Invoke(services);
		return services.BuildServiceProvider();
	}

	/// <summary>
	/// Dispatches the same message twice, each with its own context, through a handler that succeeds with
	/// <paramref name="handlerValue"/>, and returns how many times the handler ran. Both callers must receive
	/// the handler's value whether or not the second was a hit.
	/// </summary>
	internal static async Task<int> CountHandlerRunsOverTwoRequestsAsync(
		CachingMiddleware middleware,
		IDispatchMessage message,
		string handlerValue)
	{
		var handlerRuns = 0;

		ValueTask<IMessageResult> Next(IDispatchMessage m, IMessageContext c, CancellationToken ct)
		{
			handlerRuns++;
			return new(global::Excalibur.Dispatch.MessageResult.Success<string>(handlerValue));
		}

		for (var request = 0; request < 2; request++)
		{
			var context = A.Fake<IMessageContext>();
			A.CallTo(() => context.Items).Returns(new Dictionary<string, object>());

			var result = await middleware.InvokeAsync(message, context, Next, CancellationToken.None);

			result.ShouldBeAssignableTo<IMessageResult<string>>().ReturnValue.ShouldBe(handlerValue);
		}

		return handlerRuns;
	}
}
