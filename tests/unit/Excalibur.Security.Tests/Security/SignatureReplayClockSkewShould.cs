// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Features;
using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.Routing;
using Excalibur.Security;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Excalibur.Tests.Security;

/// <summary>
/// Receivers sharing a replay store accept a signature until their OWN clock passes the window. The consumed
/// mark must last until the slowest of them stops accepting, which is the window plus the clock-skew bound on
/// the store's clock.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Security")]
public sealed class SignatureReplayClockSkewShould
{
	private static readonly DateTimeOffset Start = new(2026, 11, 25, 12, 0, 0, TimeSpan.Zero);

	[Fact]
	public async Task RefuseAReplayAtAReceiverWhoseClockIsBehind_WithinTheSkewBound()
	{
		var storeClock = new FakeTimeProvider(Start);
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddSingleton<TimeProvider>(storeClock);
		_ = services.AddSingleton(KeyProvider());
		_ = services.AddMessageSigning(static o =>
		{
			o.DefaultKeyId = "k1";
			o.MaxSignatureAgeMinutes = 5;
			o.ReplayClockSkew = TimeSpan.FromMinutes(1);
		});
		using var provider = services.BuildServiceProvider();
		var options = provider.GetRequiredService<IOptions<SigningOptions>>();
		var store = provider.GetRequiredService<ISignatureReplayStore>();

		var ahead = Create(options, storeClock, store);
		var behindClock = new FakeTimeProvider(Start - TimeSpan.FromSeconds(50));
		var behind = Create(options, behindClock, store);

		var wire = await SendAsync(ahead);
		var handled = 0;
		_ = await ReceiveAsync(ahead, wire, () => handled++);

		// The store's clock is 30 seconds past the window; the slow receiver's clock is still inside it.
		storeClock.Advance(TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(30));
		behindClock.Advance(TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(30));

		var replay = await ReceiveAsync(behind, wire, () => handled++);

		handled.ShouldBe(1, "a receiver whose clock is within the skew bound must still see the consumed mark");
		replay.Succeeded.ShouldBeTrue();
	}

	private static IKeyProvider KeyProvider()
	{
		var keys = A.Fake<IKeyProvider>();
		_ = A.CallTo(() => keys.GetKeyAsync(A<string>._, A<CancellationToken>._)).Returns(Task.FromResult(new byte[32]));
		return keys;
	}

	private static MessageSigningMiddleware Create(IOptions<SigningOptions> options, TimeProvider clock, ISignatureReplayStore store) =>
		new(
			new HmacMessageSigningService(options, KeyProvider(), NullLogger<HmacMessageSigningService>.Instance, clock),
			options,
			NullLogger<MessageSigningMiddleware>.Instance,
			clock,
			serializer: null,
			replayStore: store);

	private static async Task<Dictionary<string, string>> SendAsync(MessageSigningMiddleware sender)
	{
		var context = new MessageContext();
		context.GetOrCreateRoutingFeature().RoutingDecision = RoutingDecision.Success("rabbitmq", ["rabbitmq"]);
		_ = await sender.InvokeAsync(new Probe(), context,
			static (_, _, _) => new ValueTask<IMessageResult>(MessageResult.Success()), CancellationToken.None);
		return new Dictionary<string, string>(context.GetPropagatedItems(), StringComparer.Ordinal);
	}

	private static async Task<IMessageResult> ReceiveAsync(MessageSigningMiddleware receiver, Dictionary<string, string> wire, Action onHandled)
	{
		var context = new MessageContext();
		context.SetMessageDirection(MessageDirection.Inbound);
		foreach (var (key, value) in wire)
		{
			context.SetPropagatedItem(key, value);
		}

		return await receiver.InvokeAsync(new Probe(), context, (_, _, _) =>
		{
			onHandled();
			return new ValueTask<IMessageResult>(MessageResult.Success());
		}, CancellationToken.None);
	}

	internal sealed class Probe : IDispatchAction
	{
		public string Value { get; set; } = "a";
	}
}
