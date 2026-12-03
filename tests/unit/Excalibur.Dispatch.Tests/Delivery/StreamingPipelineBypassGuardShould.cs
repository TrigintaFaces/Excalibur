// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Delivery.Pipeline;
using Excalibur.Dispatch.Diagnostics;
using Excalibur.Dispatch.Options.Configuration;

namespace Excalibur.Dispatch.Tests.Delivery;

/// <summary>
/// Author≠impl regression lock for <c>ec132p</c> — the <see cref="StreamingPipelineBypassGuard"/> that surfaces,
/// LOUDLY, which registered middleware the streaming/progress/document-stream dispatch paths bypass.
/// </summary>
/// <remarks>
/// <para>
/// The guard resolves applicability through the live <see cref="IMiddlewareApplicabilityStrategy"/> (the whole
/// pipeline's single source of truth, reading each middleware's <see cref="IDispatchMiddleware.ApplicableMessageKinds"/>
/// property). These tests exercise the real <see cref="DefaultMiddlewareApplicabilityStrategy"/>, not a stub.
/// </para>
/// <para>
/// <b>Non-vacuity:</b> a Document/All-scoped middleware MUST appear in <see cref="StreamingPipelineBypassGuard.BypassedMiddleware"/>
/// and the one-time warning (<see cref="DeliveryEventId.StreamingPipelineMiddlewareBypassed"/>, 40208) MUST fire —
/// so removing the guard's detection (or resolving no strategy) flips these RED. An Action-only middleware MUST NOT
/// be flagged, proving the guard performs real applicability filtering rather than flagging everything. The guard
/// must also never throw on a detection failure.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
public sealed class StreamingPipelineBypassGuardShould
{
	[Fact]
	public void FlagDocumentScopedMiddleware_ButNotActionOnlyMiddleware()
	{
		var strategy = CreateStrategy();
		var loggerFactory = new RecordingLoggerFactory();
		using var provider = BuildProvider(
			strategy, loggerFactory, new DocScopedMiddleware(), new ActionOnlyMiddleware());

		var guard = new StreamingPipelineBypassGuard(provider);

		// The Document/All-scoped middleware is flagged as bypassed; the Action-only one is NOT
		// (real applicability filtering, not "everything is bypassed").
		guard.BypassedMiddleware.ShouldContain(nameof(DocScopedMiddleware));
		guard.BypassedMiddleware.ShouldNotContain(nameof(ActionOnlyMiddleware));
	}

	[Fact]
	public void WarnExactlyOnce_WhenMiddlewareIsBypassed()
	{
		var strategy = CreateStrategy();
		var loggerFactory = new RecordingLoggerFactory();
		using var provider = BuildProvider(strategy, loggerFactory, new DocScopedMiddleware());

		var guard = new StreamingPipelineBypassGuard(provider);

		// Multiple streaming entry points call WarnIfBypassed; the warning must fire once per dispatcher.
		guard.CheckBypass("DispatchStreamAsync");
		guard.CheckBypass("DispatchWithProgressAsync");

		loggerFactory.CountOf(DeliveryEventId.StreamingPipelineMiddlewareBypassed).ShouldBe(1);
	}

	[Fact]
	public void NotWarn_WhenNothingIsBypassed()
	{
		var strategy = CreateStrategy();
		var loggerFactory = new RecordingLoggerFactory();
		// Only an Action-only middleware → nothing applies to Document → empty bypass set.
		using var provider = BuildProvider(strategy, loggerFactory, new ActionOnlyMiddleware());

		var guard = new StreamingPipelineBypassGuard(provider);

		guard.BypassedMiddleware.ShouldBeEmpty();
		guard.CheckBypass("DispatchStreamAsync");
		loggerFactory.CountOf(DeliveryEventId.StreamingPipelineMiddlewareBypassed).ShouldBe(0);
	}

	[Fact]
	public void ReturnEmpty_WhenNoApplicabilityStrategyIsRegistered()
	{
		var loggerFactory = new RecordingLoggerFactory();
		using var provider = BuildProvider(strategy: null, loggerFactory, new DocScopedMiddleware());

		var guard = new StreamingPipelineBypassGuard(provider);

		guard.BypassedMiddleware.ShouldBeEmpty();
	}

	[Fact]
	public void NotThrow_AndSkipOnlyTheOffender_WhenMiddlewareThrowsDuringEvaluation()
	{
		// Detection must never break dispatch: a middleware whose applicability evaluation throws is skipped,
		// while the others are still evaluated and flagged.
		var strategy = CreateStrategy();
		var loggerFactory = new RecordingLoggerFactory();
		using var provider = BuildProvider(
			strategy, loggerFactory, new DocScopedMiddleware(), new ThrowingMiddleware());

		var guard = Should.NotThrow(() => new StreamingPipelineBypassGuard(provider));

		guard.BypassedMiddleware.ShouldContain(nameof(DocScopedMiddleware));
		guard.BypassedMiddleware.ShouldNotContain(nameof(ThrowingMiddleware));
	}

	[Theory]
	[InlineData(DispatchMiddlewareStage.Authentication)]
	[InlineData(DispatchMiddlewareStage.Authorization)]
	public void RefuseStreaming_WhenSecurityMiddlewareWouldBeBypassed(DispatchMiddlewareStage stage)
	{
		// SAFETY. Streaming invokes the handler directly, so an authentication or authorization middleware
		// registered for documents never runs. Logging that and proceeding is failing open.
		using var provider = BuildProvider(
			CreateStrategy(), new RecordingLoggerFactory(), new StagedMiddleware(stage));

		var guard = new StreamingPipelineBypassGuard(provider);

		var error = Should.Throw<InvalidOperationException>(() => guard.CheckBypass("DispatchStreamAsync"));
		error.Message.ShouldContain(nameof(StagedMiddleware));
		error.Message.ShouldContain(nameof(DispatchFeatureOptions.AllowStreamingWithoutPipelineSecurity));
	}

	[Fact]
	public void AllowStreaming_WhenTheConsumerOptsOutOfPipelineSecurity()
	{
		// LIVENESS. A consumer who authorizes inside the streaming handler, as the docs describe, opts out.
		using var provider = BuildProvider(
			CreateStrategy(), new RecordingLoggerFactory(), allowWithoutSecurity: true,
			new StagedMiddleware(DispatchMiddlewareStage.Authorization));

		var guard = new StreamingPipelineBypassGuard(provider);

		Should.NotThrow(() => guard.CheckBypass("DispatchStreamAsync"));
	}

	[Fact]
	public void AllowStreaming_WhenOnlyNonSecurityMiddlewareIsBypassed()
	{
		// LIVENESS. Bypassed logging or metrics is reported, not refused.
		using var provider = BuildProvider(
			CreateStrategy(), new RecordingLoggerFactory(), new StagedMiddleware(DispatchMiddlewareStage.Logging));

		var guard = new StreamingPipelineBypassGuard(provider);

		Should.NotThrow(() => guard.CheckBypass("DispatchStreamAsync"));
	}

	// ── Helpers ──

	// The real strategy — applicability resolves from each middleware's ApplicableMessageKinds property,
	// the single source of truth the whole live pipeline consumes.
	private static IMiddlewareApplicabilityStrategy CreateStrategy() => new DefaultMiddlewareApplicabilityStrategy();

	private static ServiceProvider BuildProvider(
		IMiddlewareApplicabilityStrategy? strategy,
		ILoggerFactory loggerFactory,
		params IDispatchMiddleware[] middlewares) =>
		BuildProvider(strategy, loggerFactory, allowWithoutSecurity: false, middlewares);

	private static ServiceProvider BuildProvider(
		IMiddlewareApplicabilityStrategy? strategy,
		ILoggerFactory loggerFactory,
		bool allowWithoutSecurity,
		params IDispatchMiddleware[] middlewares)
	{
		var services = new ServiceCollection();
		_ = services.Configure<DispatchOptions>(o => o.Features.AllowStreamingWithoutPipelineSecurity = allowWithoutSecurity);
		services.AddSingleton(loggerFactory);
		if (strategy is not null)
		{
			services.AddSingleton(strategy);
		}

		foreach (var middleware in middlewares)
		{
			services.AddSingleton(middleware);
		}

		return services.BuildServiceProvider();
	}

	private sealed class DocScopedMiddleware : TestMiddlewareBase
	{
		public override MessageKinds ApplicableMessageKinds => MessageKinds.All;
	}

	private sealed class ActionOnlyMiddleware : TestMiddlewareBase
	{
		public override MessageKinds ApplicableMessageKinds => MessageKinds.Action;
	}

	private sealed class ThrowingMiddleware : TestMiddlewareBase
	{
		// The guard reads ApplicableMessageKinds during detection; throwing here proves the guard
		// skips only the offender and never breaks dispatch.
		public override MessageKinds ApplicableMessageKinds =>
			throw new InvalidOperationException("applicability boom");
	}

	private sealed class StagedMiddleware(DispatchMiddlewareStage stage) : TestMiddlewareBase
	{
		public override DispatchMiddlewareStage? Stage => stage;
	}

	private abstract class TestMiddlewareBase : IDispatchMiddleware
	{
		public virtual DispatchMiddlewareStage? Stage => null;

		public virtual MessageKinds ApplicableMessageKinds => MessageKinds.All;

		public ValueTask<IMessageResult> InvokeAsync(
			IDispatchMessage message,
			IMessageContext context,
			DispatchRequestDelegate nextDelegate,
			CancellationToken cancellationToken) =>
			throw new NotSupportedException("Test middleware is never invoked by the bypass-detection lock.");
	}

	private sealed class RecordingLoggerFactory : ILoggerFactory
	{
		private readonly List<EventId> _events = [];

		public int CountOf(int eventId) => _events.Count(e => e.Id == eventId);

		public ILogger CreateLogger(string categoryName) => new RecordingLogger(_events);

		public void AddProvider(ILoggerProvider provider)
		{
			// no-op
		}

		public void Dispose()
		{
			// no-op
		}

		private sealed class RecordingLogger(List<EventId> events) : ILogger
		{
			public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

			public bool IsEnabled(LogLevel logLevel) => true;

			public void Log<TState>(
				LogLevel logLevel,
				EventId eventId,
				TState state,
				Exception? exception,
				Func<TState, Exception?, string> formatter) =>
				events.Add(eventId);
		}
	}
}
