// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.Middleware.Inbox;
using Excalibur.Dispatch.Options.Configuration;

using Microsoft.Extensions.Logging.Abstractions;

using Shouldly;

namespace Excalibur.Integration.Tests.Data.Inbox;

/// <summary>
/// Drives the shipped <see cref="InboxMiddleware"/> over a real store through the scenario a crashed
/// holder leaves behind: delivery one is admitted and never finishes, so its entry stays in flight.
/// </summary>
/// <remarks>
/// <para>
/// SAFETY: while the holder's processing timeout is live, a redelivery is refused and its handler does
/// not run. LIVENESS: once the timeout has passed on the store's clock, a redelivery is admitted and its
/// handler runs exactly once, and a later redelivery is a settled duplicate. On a store whose admission
/// is claim-only the liveness half never happens: the entry is refused as in flight forever.
/// </para>
/// <para>
/// The "crash" is a handler that never returns. From the store's side that is indistinguishable from a
/// dead process: nothing finalizes, releases or fails the entry.
/// </para>
/// </remarks>
internal static class InboxCrashedHolderRecovery
{
	private static readonly TimeSpan ProcessingTimeout = TimeSpan.FromSeconds(2);
	private static readonly TimeSpan RecoveryDeadline = TimeSpan.FromSeconds(30);

	public static async Task RunAsync(IInboxStore store)
	{
		var middleware = new InboxMiddleware(
			Microsoft.Extensions.Options.Options.Create(
				new InboxConfigurationOptions { Enabled = true, ProcessingTimeout = ProcessingTimeout }),
			store,
			deduplicator: null,
			NullLogger<InboxMiddleware>.Instance,
			Excalibur.Dispatch.UntenantedContext.Instance,
			Microsoft.Extensions.Options.Options.Create(new Excalibur.Dispatch.TenantContextOptions()));

		var messageId = $"crashed-holder-{Guid.NewGuid():N}";
		var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var never = new TaskCompletionSource<IMessageResult>(TaskCreationOptions.RunContinuationsAsynchronously);
		var recoveredRuns = 0;

		// Delivery one: admitted, then hangs forever. Its task is deliberately never awaited to completion.
		_ = middleware.InvokeAsync(
			new Probe(),
			new MessageContext { MessageId = messageId },
			async (_, _, _) =>
			{
				entered.TrySetResult();
				return await never.Task.ConfigureAwait(false);
			},
			CancellationToken.None).AsTask();

		await entered.Task.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
		var sinceAdmitted = Stopwatch.StartNew();

		// SAFETY: the holder's timeout is live, so a redelivery must not run the handler.
		var early = await DeliverAsync(middleware, messageId, () => Interlocked.Increment(ref recoveredRuns)).ConfigureAwait(false);
		if (sinceAdmitted.Elapsed < ProcessingTimeout)
		{
			recoveredRuns.ShouldBe(0, "a redelivery inside a live processing timeout must not run the handler");
			early.Succeeded.ShouldBeFalse("a refused in-flight redelivery must not be reported as handled");
		}

		// LIVENESS: after the timeout lapses on the store's clock, one redelivery is admitted.
		IMessageResult? recovered = null;
		while (recoveredRuns == 0)
		{
			sinceAdmitted.Elapsed.ShouldBeLessThan(
				RecoveryDeadline,
				$"the entry of a holder that never returned is still refused {sinceAdmitted.Elapsed.TotalSeconds:F0}s after "
				+ $"a {ProcessingTimeout.TotalSeconds:F0}s processing timeout; the message can never be processed again");
			await Task.Delay(TimeSpan.FromMilliseconds(250)).ConfigureAwait(false);
			recovered = await DeliverAsync(middleware, messageId, () => Interlocked.Increment(ref recoveredRuns)).ConfigureAwait(false);
		}

		recovered!.Succeeded.ShouldBeTrue();
		recoveredRuns.ShouldBe(1, "the abandoned message must be processed exactly once after the timeout");

		// Settled: a further redelivery is a duplicate and runs nothing.
		var after = await DeliverAsync(middleware, messageId, () => Interlocked.Increment(ref recoveredRuns)).ConfigureAwait(false);
		after.Succeeded.ShouldBeTrue("a redelivery of a processed message is a settled duplicate");
		recoveredRuns.ShouldBe(1, "a processed message must not run its handler again");

		// The crashed holder wakes up and reports success: its finalize must not disturb the new record.
		never.SetResult(MessageResult.Success());
		var entry = await store.GetEntryAsync(messageId, ProbeName, CancellationToken.None).ConfigureAwait(false);
		entry.ShouldNotBeNull();
		entry.Status.ShouldBe(InboxStatus.Processed);
	}

	private static async Task<IMessageResult> DeliverAsync(InboxMiddleware middleware, string messageId, Action onRun) =>
		await middleware.InvokeAsync(
			new Probe(),
			new MessageContext { MessageId = messageId },
			(_, _, _) =>
			{
				onRun();
				return new ValueTask<IMessageResult>(MessageResult.Success());
			},
			CancellationToken.None).ConfigureAwait(false);

	// The middleware's second key term is the name the message DECLARES, not its CLR type name, so the
	// entry this arm reads back is addressed by the declared name.
	internal const string ProbeName = "zz.probe.crashed-holder";

	[MessageName(ProbeName)]
	internal sealed class Probe : IDispatchMessage;
}
