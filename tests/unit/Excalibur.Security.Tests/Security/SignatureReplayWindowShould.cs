// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.Json.Serialization;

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
/// Locks what a verified signature binds and for how long: the receiver's own algorithm and key, a
/// clock-skew window, and a record of accepted signatures that refuses a replay inside it.
/// </summary>
/// <remarks>
/// A real <see cref="HmacMessageSigningService"/> signs and verifies, so every arm exercises the real MAC.
/// The sender's propagated items are the wire: the receiver gets exactly those and nothing else.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Security")]
public sealed class SignatureReplayWindowShould
{
	private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 25, 12, 0, 0, 500, TimeSpan.Zero));
	private readonly IOptions<SigningOptions> _options =
		Options.Create(new SigningOptions { DefaultKeyId = "k1", MaxSignatureAgeMinutes = 5 });
	private readonly IKeyProvider _keyProvider = A.Fake<IKeyProvider>();
	private readonly MessageSigningMiddleware _middleware;
	private int _handled;

	public SignatureReplayWindowShould()
	{
		_ = A.CallTo(() => _keyProvider.GetKeyAsync(A<string>._, A<CancellationToken>._))
			.ReturnsLazily(static (string id, CancellationToken _) => Task.FromResult(System.Text.Encoding.UTF8.GetBytes(id.PadRight(32, '#'))));
		_middleware = Create(_time);
	}

	[Fact]
	public async Task RunTheHandlerForASignatureMadeBySendingTheMessage()
	{
		var wire = await SendAsync(new Probe { Value = "a" });

		var result = await ReceiveAsync(new Probe { Value = "a" }, wire);

		result.Succeeded.ShouldBeTrue(result.ErrorMessage);
		_handled.ShouldBe(1);
	}

	/// <summary>
	/// A CloudEvents transport carries the signature as extension attributes, whose names CloudEvents requires
	/// to be lower-case, and the inbound pump hands the pipeline the decoded event. The signature must be read
	/// from there.
	/// </summary>
	[Fact]
	public async Task VerifyASignatureCarriedAsCloudEventExtensionAttributes()
	{
		var wire = await SendAsync(new Probe { Value = "a" });
		var cloudEvent = new CloudNative.CloudEvents.CloudEvent
		{
			Id = "ce-1",
			Type = "probe",
			Source = new Uri("urn:test"),
		};
		foreach (var (key, value) in wire)
		{
			cloudEvent.SetAttributeFromString(new string(key.Select(char.ToLowerInvariant).ToArray()), value);
		}

		var context = new MessageContext();
		context.SetMessageDirection(MessageDirection.Inbound);
		context.Items["cloudevent"] = cloudEvent;

		var result = await _middleware.InvokeAsync(new Probe { Value = "a" }, context, Handle, CancellationToken.None);

		result.Succeeded.ShouldBeTrue(result.ErrorMessage);
		_handled.ShouldBe(1);
	}

	[Fact]
	public async Task NotHandleTheSameSignatureTwice()
	{
		var wire = await SendAsync(new Probe { Value = "a" });
		_ = await ReceiveAsync(new Probe { Value = "a" }, wire);

		var replay = await ReceiveAsync(new Probe { Value = "a" }, wire);

		_handled.ShouldBe(1, "a replayed signature inside the window must not run the handler again");
		replay.Succeeded.ShouldBeTrue("a duplicate is acknowledged, not failed, so a transport stops redelivering it");
	}

	[Fact]
	public async Task NotHandleAReplayWhoseSignatureIsSpelledDifferently()
	{
		var wire = await SendAsync(new Probe { Value = "a" });
		_ = await ReceiveAsync(new Probe { Value = "a" }, wire);

		// Base64 decoding ignores whitespace, so this is the same signature under a different spelling.
		var respelled = new Dictionary<string, string>(wire, StringComparer.Ordinal)
		{
			["MessageSignature"] = wire["MessageSignature"].Insert(4, " "),
		};
		_ = await ReceiveAsync(new Probe { Value = "a" }, respelled);

		_handled.ShouldBe(1, "replay detection must key on what was authenticated, not on the header's spelling");
	}

	[Fact]
	public async Task HandleARedeliveryWhoseFirstHandlingFailed()
	{
		var wire = await SendAsync(new Probe { Value = "a" });
		_ = await ReceiveAsync(new Probe { Value = "a" }, wire, fail: true);

		var redelivery = await ReceiveAsync(new Probe { Value = "a" }, wire);

		redelivery.Succeeded.ShouldBeTrue(redelivery.ErrorMessage);
		_handled.ShouldBe(2, "a failed handling releases its claim so the redelivery is processed");
	}

	/// <summary>
	/// A duplicate arriving while the first copy is still being handled is NOT a duplicate success: the first
	/// copy may still fail or never finish. It gets a non-success result so the transport redelivers it later.
	/// If the first copy then never completes (a crash: no release), its claim lapses after the claim lease,
	/// and a redelivery inside the replay window runs the handler.
	/// </summary>
	[Fact]
	public async Task AnswerInFlight_ThenRunARedeliveryAfterACrashedClaimLapses()
	{
		var wire = await SendAsync(new Probe { Value = "a" });
		var firstStarted = new TaskCompletionSource();
		var neverCompletes = new TaskCompletionSource<IMessageResult>();

		// The first delivery enters its handler and never comes back: from the guard's side, a crash.
		var first = ReceiveWithAsync(wire, (_, _, _) =>
		{
			_handled++;
			firstStarted.SetResult();
			return new ValueTask<IMessageResult>(neverCompletes.Task);
		});
		await firstStarted.Task;

		var concurrent = await ReceiveAsync(new Probe { Value = "a" }, wire);

		concurrent.Succeeded.ShouldBeFalse("a copy still in flight elsewhere is not a completed duplicate");
		_handled.ShouldBe(1, "the in-flight answer must not run the handler");

		_time.Advance(_options.Value.ReplayClaimLease + TimeSpan.FromSeconds(1));
		var redelivery = await ReceiveAsync(new Probe { Value = "a" }, wire);

		redelivery.Succeeded.ShouldBeTrue(redelivery.ErrorMessage);
		_handled.ShouldBe(2, "a claim whose holder never finished must lapse, or the message is lost");
		first.IsCompleted.ShouldBeFalse();
	}

	/// <summary>
	/// Success is recorded whether or not the successful copy still holds the claim. A copy slower than the
	/// lease loses its claim to a redelivery; if it then succeeds and the redelivery fails and releases, the
	/// message has still been handled, so a replay inside the window must be refused.
	/// </summary>
	[Fact]
	public async Task RecordASuccessEvenWhenTheClaimWasTakenOverMeanwhile()
	{
		var wire = await SendAsync(new Probe { Value = "a" });
		var slowStarted = new TaskCompletionSource();
		var slowFinish = new TaskCompletionSource<IMessageResult>();
		var slow = ReceiveWithAsync(wire, (_, _, _) =>
		{
			_handled++;
			slowStarted.SetResult();
			return new ValueTask<IMessageResult>(slowFinish.Task);
		});
		await slowStarted.Task;

		_time.Advance(_options.Value.ReplayClaimLease + TimeSpan.FromSeconds(1));
		var takeoverStarted = new TaskCompletionSource();
		var takeoverFinish = new TaskCompletionSource<IMessageResult>();
		var takeover = ReceiveWithAsync(wire, (_, _, _) =>
		{
			_handled++;
			takeoverStarted.SetResult();
			return new ValueTask<IMessageResult>(takeoverFinish.Task);
		});
		await takeoverStarted.Task;

		slowFinish.SetResult(MessageResult.Success());
		(await slow).Succeeded.ShouldBeTrue();
		takeoverFinish.SetResult(MessageResult.Failed(MessageProblemDetails.InternalError("redelivery failed")));
		_ = await takeover;

		var replay = await ReceiveAsync(new Probe { Value = "a" }, wire);

		_handled.ShouldBe(2, "the message was handled successfully once; a replay must not run it again");
		replay.Succeeded.ShouldBeTrue();
	}

	[Fact]
	public async Task StillRefuseADuplicateOfACompletedMessageAfterTheClaimLeaseLapses()
	{
		var wire = await SendAsync(new Probe { Value = "a" });
		_ = await ReceiveAsync(new Probe { Value = "a" }, wire);
		_time.Advance(_options.Value.ReplayClaimLease + TimeSpan.FromSeconds(1));

		var replay = await ReceiveAsync(new Probe { Value = "a" }, wire);

		replay.Succeeded.ShouldBeTrue();
		_handled.ShouldBe(1, "a consumed mark lasts for the whole replay window, not only the claim lease");
	}

	[Fact]
	public async Task RefuseASignatureOlderThanTheWindow()
	{
		var wire = await SendAsync(new Probe { Value = "a" });
		_time.Advance(TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(1));

		var result = await ReceiveAsync(new Probe { Value = "a" }, wire);

		result.Succeeded.ShouldBeFalse();
		_handled.ShouldBe(0);
	}

	[Fact]
	public async Task AcceptASignatureAtTheEdgeOfTheWindow()
	{
		var wire = await SendAsync(new Probe { Value = "a" });
		_time.Advance(TimeSpan.FromMinutes(5) - TimeSpan.FromSeconds(1));

		var result = await ReceiveAsync(new Probe { Value = "a" }, wire);

		result.Succeeded.ShouldBeTrue(result.ErrorMessage);
	}

	[Fact]
	public async Task RefuseASignatureFromTooFarInTheFuture()
	{
		var ahead = new FakeTimeProvider(_time.GetUtcNow() + TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(2));
		var wire = await SendAsync(new Probe { Value = "a" }, sender: Create(ahead));

		var result = await ReceiveAsync(new Probe { Value = "a" }, wire);

		result.Succeeded.ShouldBeFalse();
	}

	[Fact]
	public async Task RefuseAMessageWhoseBodyChanged()
	{
		var wire = await SendAsync(new Probe { Value = "a" });

		var result = await ReceiveAsync(new Probe { Value = "b" }, wire);

		result.Succeeded.ShouldBeFalse();
		_handled.ShouldBe(0);
	}

	[Fact]
	public async Task RefuseAMessageRelabelledToAnotherTenant()
	{
		var wire = await SendAsync(new Probe { Value = "a" }, tenant: "tenant-a");
		var relabelled = new Dictionary<string, string>(wire, StringComparer.Ordinal) { ["SignedTenantId"] = "tenant-b" };

		var result = await ReceiveAsync(new Probe { Value = "a" }, relabelled);

		result.Succeeded.ShouldBeFalse();
		_handled.ShouldBe(0);
	}

	[Fact]
	public async Task RefuseAMessageWhoseSigningTimeWasMoved()
	{
		var wire = await SendAsync(new Probe { Value = "a" });
		var moved = new Dictionary<string, string>(wire, StringComparer.Ordinal)
		{
			["SignedAt"] = (long.Parse(wire["SignedAt"], System.Globalization.CultureInfo.InvariantCulture) + 1)
				.ToString(System.Globalization.CultureInfo.InvariantCulture),
		};

		var result = await ReceiveAsync(new Probe { Value = "a" }, moved);

		result.Succeeded.ShouldBeFalse();
	}

	[Fact]
	public async Task UseTheReceiversAlgorithmAndKeyRatherThanTheSenders()
	{
		var wire = await SendAsync(new Probe { Value = "a" });
		var claims = new Dictionary<string, string>(wire, StringComparer.Ordinal)
		{
			["SignatureAlgorithm"] = nameof(SigningAlgorithm.HMACSHA512),
			["SigningKeyId"] = "attacker-key",
		};

		var result = await ReceiveAsync(new Probe { Value = "a" }, claims);

		result.Succeeded.ShouldBeTrue("a sender cannot pick the algorithm or key the receiver verifies with");
		_handled.ShouldBe(1);
	}

	[Fact]
	public async Task VerifyAnInboundMessageEvenWhenItsHeadersClaimItIsOutgoing()
	{
		var context = new MessageContext();
		context.SetMessageDirection(MessageDirection.Inbound);
		context.SetItem("MessageDirection", "Outgoing");

		var result = await _middleware.InvokeAsync(new Probe { Value = "a" }, context, Handle, CancellationToken.None);

		result.Succeeded.ShouldBeFalse();
		_handled.ShouldBe(0);
	}

	[Fact]
	public void NotMarkAChildOfAReceivedMessageAsReceived()
	{
		var parent = new MessageContext();
		parent.SetMessageDirection(MessageDirection.Inbound);

		parent.CreateChildContext().GetMessageDirection().ShouldBe(MessageDirection.Unspecified);
	}

	[Fact]
	public async Task NotSignALocalDispatch()
	{
		var context = new MessageContext();

		_ = await _middleware.InvokeAsync(new Probe { Value = "a" }, context, Handle, CancellationToken.None);

		context.GetPropagatedItems().ShouldNotContainKey("MessageSignature");
		_handled.ShouldBe(1);
	}

	private MessageSigningMiddleware Create(TimeProvider time) =>
		new(
			new HmacMessageSigningService(_options, _keyProvider, NullLogger<HmacMessageSigningService>.Instance, time),
			_options,
			NullLogger<MessageSigningMiddleware>.Instance,
			time);

	private async Task<Dictionary<string, string>> SendAsync(Probe message, string? tenant = null, MessageSigningMiddleware? sender = null)
	{
		var context = new MessageContext();
		if (tenant is not null)
		{
			context.GetOrCreateIdentityFeature().TenantId = tenant;
		}

		context.GetOrCreateRoutingFeature().RoutingDecision = RoutingDecision.Success("rabbitmq", ["rabbitmq"]);

		var signedBeforeSend = false;
		_ = await (sender ?? _middleware).InvokeAsync(
			message,
			context,
			(_, c, _) =>
			{
				// The terminal step is where a transport writes headers: the signature must already be there.
				signedBeforeSend = c.GetPropagatedItem("MessageSignature") is not null;
				return new ValueTask<IMessageResult>(MessageResult.Success());
			},
			CancellationToken.None);

		signedBeforeSend.ShouldBeTrue("the signature must be on the context before the transport sends");
		return new Dictionary<string, string>(context.GetPropagatedItems(), StringComparer.Ordinal);
	}

	private async Task<IMessageResult> ReceiveAsync(Probe message, Dictionary<string, string> wire, bool fail = false)
	{
		var context = new MessageContext();
		context.SetMessageDirection(MessageDirection.Inbound);
		foreach (var (key, value) in wire)
		{
			context.SetPropagatedItem(key, value);
		}

		return await _middleware.InvokeAsync(
			message,
			context,
			fail ? HandleAndFail : Handle,
			CancellationToken.None);
	}

	private Task<IMessageResult> ReceiveWithAsync(Dictionary<string, string> wire, DispatchRequestDelegate handler)
	{
		var context = new MessageContext();
		context.SetMessageDirection(MessageDirection.Inbound);
		foreach (var (key, value) in wire)
		{
			context.SetPropagatedItem(key, value);
		}

		return _middleware.InvokeAsync(new Probe { Value = "a" }, context, handler, CancellationToken.None).AsTask();
	}

	private ValueTask<IMessageResult> Handle(IDispatchMessage message, IMessageContext context, CancellationToken cancellationToken)
	{
		_handled++;
		return new ValueTask<IMessageResult>(MessageResult.Success());
	}

	private ValueTask<IMessageResult> HandleAndFail(IDispatchMessage message, IMessageContext context, CancellationToken cancellationToken)
	{
		_handled++;
		return new ValueTask<IMessageResult>(MessageResult.Failed(MessageProblemDetails.InternalError("handler failed")));
	}

	internal sealed class Probe : IDispatchAction
	{
		[JsonPropertyName("value")]
		public string? Value { get; set; }
	}
}
