// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Hosting.AwsLambda;
using Excalibur.Dispatch.Hosting.Serverless;

using Microsoft.Extensions.Options;

namespace Excalibur.Dispatch.Hosting.Serverless.Tests;

/// <summary>
/// Cold-start warm-up must pay the first-invocation cost that a consumer would otherwise pay: composing the
/// dispatcher and its middleware pipeline. It must do so without dispatching anything.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Platform")]
public sealed class ColdStartWarmupComposesThePipelineShould
{
	[Fact]
	public async Task ComposeTheDispatchPipelineDuringWarmup()
	{
		var counter = new MiddlewareCounter();
		await using var provider = BuildProvider(counter, coldStartEnabled: true);

		counter.Constructed.ShouldBe(0, "nothing is composed before warm-up");

		await provider.GetRequiredService<IColdStartOptimizer>().WarmupAsync();

		counter.Constructed.ShouldBeGreaterThan(0, "warm-up must build the pipeline the first invocation would otherwise build");
		counter.Invoked.ShouldBe(0, "warm-up must not dispatch a message through consumer middleware");
	}

	[Fact]
	public async Task ComposeNothingWhenColdStartOptimizationIsDisabled()
	{
		var counter = new MiddlewareCounter();
		await using var provider = BuildProvider(counter, coldStartEnabled: false);

		await provider.GetRequiredService<IColdStartOptimizer>().WarmupAsync();

		counter.Constructed.ShouldBe(0);
	}

	private static ServiceProvider BuildProvider(MiddlewareCounter counter, bool coldStartEnabled)
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddSingleton(counter);
		_ = services.AddDispatch(dispatch => dispatch.UseMiddleware<CountingMiddleware>());
		_ = services.AddAwsLambdaServerless();
		_ = services.Configure<AwsLambdaOptions>(o => o.ColdStartOptimizationEnabled = coldStartEnabled);
		return services.BuildServiceProvider();
	}

	internal sealed class MiddlewareCounter
	{
		private int _constructed;
		private int _invoked;

		public int Constructed => Volatile.Read(ref _constructed);

		public int Invoked => Volatile.Read(ref _invoked);

		public void OnConstructed() => Interlocked.Increment(ref _constructed);

		public void OnInvoked() => Interlocked.Increment(ref _invoked);
	}

	internal sealed class CountingMiddleware : IDispatchMiddleware
	{
		private readonly MiddlewareCounter _counter;

		public CountingMiddleware(MiddlewareCounter counter)
		{
			_counter = counter;
			_counter.OnConstructed();
		}

		public DispatchMiddlewareStage? Stage => DispatchMiddlewareStage.PreProcessing;

		public ValueTask<IMessageResult> InvokeAsync(
			IDispatchMessage message,
			IMessageContext context,
			DispatchRequestDelegate nextDelegate,
			CancellationToken cancellationToken)
		{
			_counter.OnInvoked();
			return nextDelegate(message, context, cancellationToken);
		}
	}
}
