// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Outbox.Outbox;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Excalibur.Outbox.Tests.Outbox;

/// <summary>
/// Proves that a consumer's OWN implementation of <see cref="IOutboxPublisher" /> is resolved through a
/// real container and actually driven by the drain loop.
/// </summary>
/// <remarks>
/// <para>
/// WHY THIS EXISTS WHEN A BACKGROUND-SERVICE TEST ALREADY DOES. There is an existing arm that drives the
/// drain and asserts the publisher is called, and it is a good test of the loop. It does not establish
/// this property, for two reasons that are both named in the project's testing rules. It uses a MOCKING
/// LIBRARY fake rather than a hand-written implementation, so it re-tests the loop rather than the
/// contract a consumer must satisfy; and it CONSTRUCTS the service with the publisher passed in, which
/// proves the component works when handed its dependencies and says nothing about whether the real
/// container resolves one.
/// </para>
/// <para>
/// <c>IOutboxPublisher</c> is one of five extension points our own documentation tells consumers to
/// implement. Measured before writing this: a search for a type declaring <c>IOutboxPublisher</c> in its
/// base list across the whole test tree returned ZERO files, against 56 for <c>IDispatchMiddleware</c>
/// and 3 for <c>IPipelineProfile</c> using the same query — so the query discriminates and the zero was
/// real. Nothing anywhere proved that a consumer who did exactly what the documentation says gets their
/// implementation used.
/// </para>
/// <para>
/// BOTH SUPPORTED SHAPES ARE COVERED, which is the safety-and-liveness pairing rather than one arm. The
/// resolve is deliberately OPTIONAL in the framework — <c>GetService</c>, not
/// <c>GetRequiredService</c> — because an outbox configured without a publisher is a legal state. So an
/// arm proving the publisher is used is satisfied by a framework that REQUIRES one and throws otherwise,
/// which would break every consumer who registers none. The second arm forbids that.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Outbox")]
public sealed class ForeignOutboxPublisherSubstitutabilityShould
{
	[Fact]
	public async Task BeResolvedFromTheRealContainerAndDrivenByTheDrainLoop()
	{
		var publisher = new CountingForeignPublisher();

		var services = new ServiceCollection();
		_ = services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
		_ = services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
		_ = services.AddSingleton<IOptions<OutboxProcessingOptions>>(
			new OptionsWrapper<OutboxProcessingOptions>(new OutboxProcessingOptions
			{
				Enabled = true,
				PollingInterval = TimeSpan.FromMilliseconds(25),
			}));

		// The consumer's registration, exactly as a consumer would write it.
		_ = services.AddSingleton<IOutboxPublisher>(publisher);

		await using var provider = services.BuildServiceProvider();

		// Resolved through the REAL container by the framework's own factory, not handed in by the test.
		provider.GetService<IOutboxPublisher>().ShouldBeSameAs(
			publisher,
			"the container must hand back the consumer's own instance. If this fails the rest of the arm "
			+ "is measuring the framework's default publisher and would pass while a consumer's "
			+ "registration was being ignored.");

		var service = OutboxBackgroundService.Create(provider);

		await service.StartAsync(CancellationToken.None).ConfigureAwait(false);
		try
		{
			var deadline = DateTimeOffset.UtcNow.AddSeconds(30);
			while (Volatile.Read(ref publisher.PendingCalls) == 0 && DateTimeOffset.UtcNow < deadline)
			{
				await Task.Delay(10, CancellationToken.None).ConfigureAwait(false);
			}
		}
		finally
		{
			await service.StopAsync(CancellationToken.None).ConfigureAwait(false);
		}

		Volatile.Read(ref publisher.PendingCalls).ShouldBeGreaterThan(
			0,
			"the drain loop must call the publisher the container resolved. A consumer who implements "
			+ "IOutboxPublisher because our documentation names it an extension point, and registers it "
			+ "the documented way, must have it driven — otherwise their implementation is advertised and "
			+ "unwired, and nothing they can observe from outside says so.");
	}

	[Fact]
	public void StillStartWhenAConsumerRegistersNoPublisherAtAll()
	{
		// THE LIVENESS HALF. The framework resolves the publisher with GetService rather than
		// GetRequiredService on purpose: an outbox configured without one is a legal state. Without this
		// arm, the arm above is satisfied by a framework that demands a publisher and throws when none is
		// registered, which would break every consumer who registers none — and that failure would look
		// like correct enforcement rather than a regression.
		var services = new ServiceCollection();
		_ = services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
		_ = services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
		_ = services.AddSingleton<IOptions<OutboxProcessingOptions>>(
			new OptionsWrapper<OutboxProcessingOptions>(new OutboxProcessingOptions { Enabled = false }));

		using var provider = services.BuildServiceProvider();

		var service = Should.NotThrow(
			() => OutboxBackgroundService.Create(provider),
			"creating the background service with NO IOutboxPublisher registered must succeed. The "
			+ "resolve is optional by design, and making it required would be a breaking change for "
			+ "every consumer who configures an outbox store without a publisher.");

		service.ShouldNotBeNull();
	}

	/// <summary>
	/// A consumer's implementation, written by hand against the published interface and deriving from
	/// nothing of ours.
	/// </summary>
	/// <remarks>
	/// Hand-written rather than a mocking-library fake on purpose. A fake is generated against the
	/// interface and will satisfy any shape it is given; a hand-written type stops compiling when the
	/// interface gains a member, which is the signal a consumer would actually receive. It derives from
	/// no first-party base, so the members under test are supplied here and not inherited.
	/// </remarks>
	private sealed class CountingForeignPublisher : IOutboxPublisher
	{
		public int PendingCalls;

		public Task<OutboundMessage> PublishAsync(
			object message, string destination, DateTimeOffset? scheduledAt, CancellationToken cancellationToken) =>
			throw new NotSupportedException("This arm drives the drain loop, which does not call PublishAsync.");

		public Task<PublishingResult> PublishPendingMessagesAsync(CancellationToken cancellationToken)
		{
			_ = Interlocked.Increment(ref PendingCalls);
			return Task.FromResult(PublishingResult.Success(0));
		}

		public Task<PublishingResult> PublishScheduledMessagesAsync(CancellationToken cancellationToken) =>
			Task.FromResult(PublishingResult.Success(0));

		public Task<PublishingResult> RetryFailedMessagesAsync(int maxRetries, CancellationToken cancellationToken) =>
			Task.FromResult(PublishingResult.Success(0));

		public PublisherStatistics GetStatistics() => new();
	}
}
