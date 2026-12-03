// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Compliance;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Excalibur.AuditLogging.Tests.Export;

/// <summary>
/// An exporter call is abandoned before the lease its renew set has ended, so a lapsed claimant is never still
/// delivering when another forwarder may claim the intent.
/// </summary>
/// <remarks>
/// RED input: the call's deadline was the full lease measured from AFTER the renew returned, so it ran past the
/// database lease by the renew's round trip. Here the renew takes a simulated two seconds; the old deadline fires at
/// start + 2s + lease, after the lease the database computed from start + lease at the latest.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "AuditLogging")]
public sealed class AnExportCallEndsBeforeItsLeaseShould
{
	private static readonly TimeSpan Lease = TimeSpan.FromSeconds(30);

	[Fact]
	public async Task Abandon_a_hung_call_before_the_lease_measured_from_the_renew_request_ends()
	{
		var clock = new FakeTimeProvider();
		var exporter = new HungExporter();
		var outbox = new SlowRenewOutbox(clock, renewTakes: TimeSpan.FromSeconds(2));
		var forwarder = new AuditExportForwarder(
			outbox,
			[exporter],
			Microsoft.Extensions.Options.Options.Create(new AuditExportOptions { LeaseDuration = Lease }),
			NullLogger<AuditExportForwarder>.Instance,
			clock);

		var pass = forwarder.RunOnceAsync(CancellationToken.None);
		await exporter.Started.Task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(true);

		// The deadline is registered synchronously right after the call starts; give that thread a moment.
		await Task.Delay(TimeSpan.FromMilliseconds(200)).ConfigureAwait(true);

		// The renew began at T and the database's lease ends no earlier than T + Lease. Advance to just before it.
		clock.Advance(Lease - TimeSpan.FromSeconds(2) - TimeSpan.FromMilliseconds(1));
		(await Task.WhenAny(pass, Task.Delay(TimeSpan.FromSeconds(10))).ConfigureAwait(true))
			.ShouldBe(pass, "the call must be abandoned before the lease ends, not a round trip after it");
		_ = await pass.ConfigureAwait(true);
		outbox.FailedWith.ShouldNotBeNull().ShouldContain("did not finish within the lease");
	}

	[Fact]
	public void Keep_a_margin_of_a_tenth_of_the_lease_up_to_five_seconds()
	{
		AuditExportForwarder.LeaseMargin(TimeSpan.FromSeconds(10)).ShouldBe(TimeSpan.FromSeconds(1));
		AuditExportForwarder.LeaseMargin(TimeSpan.FromMinutes(5)).ShouldBe(TimeSpan.FromSeconds(5));
	}

	private sealed class SlowRenewOutbox(FakeTimeProvider clock, TimeSpan renewTakes) : IAuditExportOutbox
	{
		private int _claimed;

		public TaskCompletionSource Renewed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

		public string? FailedWith { get; private set; }

		public IReadOnlyList<string> ExporterNames { get; } = ["hung"];

		public Task EnsureTableExistsAsync(CancellationToken cancellationToken) => Task.CompletedTask;

		public Task<IReadOnlyList<ExportIntent>> ClaimAsync(CancellationToken cancellationToken) =>
			Task.FromResult<IReadOnlyList<ExportIntent>>(Interlocked.Exchange(ref _claimed, 1) == 0
				?
				[
					new ExportIntent
					{
						OutboxId = 1,
						EventId = "e-1",
						ExporterName = "hung",
						Attempts = 1,
						ClaimToken = Guid.NewGuid(),
						Payload = AuditExport.Serialize(new AuditEvent
						{
							EventId = "e-1",
							EventType = AuditEventType.DataAccess,
							Action = "read",
							Outcome = AuditOutcome.Success,
							Timestamp = DateTimeOffset.UnixEpoch,
							ActorId = "actor",
						}),
					},
				]
				: []);

		public Task<bool> RenewAsync(ExportIntent intent, CancellationToken cancellationToken)
		{
			clock.Advance(renewTakes);
			_ = Renewed.TrySetResult();
			return Task.FromResult(true);
		}

		public Task<int> CompleteAsync(ExportIntent intent, CancellationToken cancellationToken) => Task.FromResult(1);

		public Task<bool?> FailAsync(ExportIntent intent, string error, bool permanent, CancellationToken cancellationToken)
		{
			FailedWith = error;
			return Task.FromResult<bool?>(false);
		}
	}

	private sealed class HungExporter : IAuditLogExporter
	{
		public string Name => "hung";

		public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

		public Task<AuditExportResult> ExportAsync(AuditEvent auditEvent, CancellationToken cancellationToken)
		{
			_ = Started.TrySetResult();
			return new TaskCompletionSource<AuditExportResult>().Task;
		}

		public Task<AuditExportBatchResult> ExportBatchAsync(IReadOnlyList<AuditEvent> auditEvents, CancellationToken cancellationToken) =>
			throw new NotSupportedException();

		public Task<AuditExporterHealthResult> CheckHealthAsync(CancellationToken cancellationToken) =>
			throw new NotSupportedException();
	}
}
