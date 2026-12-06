// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Transport;
using Excalibur.Dispatch.Transport.Grpc;

using Grpc.Core;

using Microsoft.Extensions.Logging.Abstractions;

using Shouldly;

using Xunit;

namespace Excalibur.Dispatch.Transport.Tests.Grpc;

/// <summary>
/// A send cancelled through the caller's token is never reported to that caller as a permanent,
/// non-retryable delivery failure.
/// </summary>
/// <remarks>
/// <para>
/// <b>The defect this binds, and why it loses messages silently.</b> A gRPC call cancelled through its
/// token surfaces as <see cref="RpcException"/> with <see cref="StatusCode.Cancelled"/> — never as an
/// <see cref="OperationCanceledException"/>. Both send paths caught <see cref="RpcException"/> with no
/// status filter and classified it through a transient-status set that did not include
/// <see cref="StatusCode.Cancelled"/>, so a shutdown mid-send returned
/// <c>SendResult.Failure(…, IsRetryable: false)</c> — and on the batch path returned that for EVERY
/// message, with <c>SuccessCount = 0</c>. A consumer that honours <c>IsRetryable</c> then permanently
/// drops messages that were never sent, and nothing downstream ever learns. The loss is silent, which
/// is what makes it worse than a crash on the same path.
/// </para>
/// <para>
/// <b>Why the assertion is a THROW rather than a retryable flag.</b> A cancellation is not a delivery
/// outcome at all, and <see cref="SendResult"/> has no state for "not attempted" — so any value it
/// returns asserts something that did not happen. Throwing hands the decision back to the caller's own
/// cancellation handling, and matches the sibling that already does this correctly,
/// <c>src/Dispatch/Excalibur.Dispatch.Transport.AwsSqs/Sqs/AwsSqsSendClient.cs:69</c>.
/// </para>
/// <para>
/// <b>RED by construction.</b> Remove either <c>catch (Exception error) when
/// (cancellationToken.IsCancellationRequested …)</c> clause from <c>GrpcTransportSender</c> and the
/// matching safety arm fails, because the method returns a non-retryable failure instead of throwing.
/// The LIVENESS arm fails against the cheapest way to pass the safety arms — a sender that throws
/// <see cref="OperationCanceledException"/> for any <see cref="StatusCode.Cancelled"/> whether or not
/// the caller cancelled — and the retryability arm fails if <see cref="StatusCode.Cancelled"/> is
/// dropped from the transient set again.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Transport")]
public sealed class GrpcSenderDoesNotReportACancelledSendAsPermanentShould
{
	// ---- SAFETY: a cancelled caller token must not produce a delivery verdict ----

	[Fact]
	public async Task Throw_RatherThanReturnANonRetryableFailure_WhenASingleSendIsCancelled()
	{
		var sender = CreateSender();
		using var cts = new CancellationTokenSource();
		await cts.CancelAsync();

		var thrown = await Record.ExceptionAsync(
			() => sender.SendAsync(Message("m-1"), cts.Token));

		_ = thrown.ShouldNotBeNull("a cancelled send must not return a delivery verdict at all");
		_ = thrown.ShouldBeAssignableTo<OperationCanceledException>(
			$"expected a cancellation, got {thrown.GetType().Name}: {thrown.Message}");
	}

	[Fact]
	public async Task Throw_RatherThanFailEveryMessage_WhenABatchSendIsCancelled()
	{
		var sender = CreateSender();
		using var cts = new CancellationTokenSource();
		await cts.CancelAsync();

		var thrown = await Record.ExceptionAsync(
			() => sender.SendBatchAsync(Batch("m-1", "m-2", "m-3"), cts.Token));

		_ = thrown.ShouldNotBeNull(
			"a cancelled batch must not be reported as three permanent failures: nothing was sent, so "
			+ "nothing would be retried");
		_ = thrown.ShouldBeAssignableTo<OperationCanceledException>(
			$"expected a cancellation, got {thrown.GetType().Name}: {thrown.Message}");
	}

	// ---- LIVENESS: the fix must not swallow a server-initiated cancellation as our own ----

	[Fact]
	public async Task Return_ARetryableFailure_WhenTheSERVERCancelsAndOurTokenIsLive()
	{
		// The caller never cancelled. A Cancelled status here was initiated by the peer, so this IS a
		// delivery outcome and must be reported as one -- retryable, because nothing was delivered.
		var sender = CreateSender();

		var result = await sender.SendAsync(Message("m-1"), CancellationToken.None);

		result.IsSuccess.ShouldBeFalse();
		result.Error.ShouldNotBeNull();
		result.Error!.IsRetryable.ShouldBeTrue(
			"a server-initiated cancellation delivered nothing, so a consumer must be told to retry it. "
			+ "Classifying it permanent is how a message that was never sent gets dropped.");
	}

	[Fact]
	public async Task Return_ARetryableFailureForEveryMessage_WhenTheSERVERCancelsABatch()
	{
		var sender = CreateSender();

		var result = await sender.SendBatchAsync(Batch("m-1", "m-2"), CancellationToken.None);

		result.TotalMessages.ShouldBe(2);
		result.SuccessCount.ShouldBe(0);
		result.FailureCount.ShouldBe(2);
		result.Results.ShouldAllBe(r => r.Error!.IsRetryable);
	}

	private static GrpcTransportSender CreateSender() =>
		new(
			new CancellingCallInvoker(),
			Microsoft.Extensions.Options.Options.Create(new GrpcTransportOptions
			{
				Destination = "svc",
				SendMethodPath = "/svc/Send",
				SendBatchMethodPath = "/svc/SendBatch",
				DeadlineSeconds = 10,
			}),
			NullLogger<GrpcTransportSender>.Instance);

	private static TransportMessage Message(string id) => new() { Id = id, Body = new byte[] { 1 } };

	private static List<TransportMessage> Batch(params string[] ids) =>
		[.. ids.Select(Message)];

	/// <summary>
	/// A fake <see cref="CallInvoker"/> that answers every RPC the way a real cancelled gRPC call does:
	/// <see cref="RpcException"/> carrying <see cref="StatusCode.Cancelled"/>. Measured against
	/// Grpc.Net.Client on this stack — a cancelled call never surfaces an
	/// <see cref="OperationCanceledException"/>, which is the whole reason the production filter cannot
	/// be typed on one.
	/// </summary>
	private sealed class CancellingCallInvoker : CallInvoker
	{
		private static RpcException Cancelled() =>
			new(new Status(StatusCode.Cancelled, "Call canceled by the peer."));

		public override AsyncUnaryCall<TResponse> AsyncUnaryCall<TRequest, TResponse>(
			Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request) =>
			new(
				Task.FromException<TResponse>(Cancelled()),
				Task.FromResult(new global::Grpc.Core.Metadata()),
				() => new Status(StatusCode.Cancelled, "Call canceled by the peer."),
				() => new global::Grpc.Core.Metadata(),
				() => { });

		public override TResponse BlockingUnaryCall<TRequest, TResponse>(
			Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request) =>
			throw new NotSupportedException();

		public override AsyncServerStreamingCall<TResponse> AsyncServerStreamingCall<TRequest, TResponse>(
			Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request) =>
			throw new NotSupportedException();

		public override AsyncClientStreamingCall<TRequest, TResponse> AsyncClientStreamingCall<TRequest, TResponse>(
			Method<TRequest, TResponse> method, string? host, CallOptions options) =>
			throw new NotSupportedException();

		public override AsyncDuplexStreamingCall<TRequest, TResponse> AsyncDuplexStreamingCall<TRequest, TResponse>(
			Method<TRequest, TResponse> method, string? host, CallOptions options) =>
			throw new NotSupportedException();
	}
}
