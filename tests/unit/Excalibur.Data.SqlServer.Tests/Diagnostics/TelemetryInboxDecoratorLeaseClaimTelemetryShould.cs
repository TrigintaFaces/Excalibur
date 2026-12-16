// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.Metrics;

using Excalibur.Dispatch;
using Excalibur.Inbox.Diagnostics;

namespace Excalibur.Data.SqlServer.Tests.Diagnostics;

/// <summary>
///     Verifies the lease-based claim overload of <see cref="TelemetryInboxStoreDecorator" /> emits its
///     operation telemetry. This overload is the path <c>InboxMiddleware</c> full-mode uses, and it
///     previously forwarded to the inner store without recording any measurement.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Inbox")]
[Trait("Pattern", "STORE")]
public sealed class TelemetryInboxDecoratorLeaseClaimTelemetryShould
{
	private const string OperationTagKey = "operation";
	private const string LeaseClaimOperation = "try_claim_lease";

	[Fact]
	public async Task EmitTryClaimLeaseTelemetry_OnTheLeaseAcquisition()
	{
		var inner = A.Fake<IInboxStore>(b => b.Implements<ILeasedInboxStore>());
		A.CallTo(() => ((ILeasedInboxStore)inner).TryAcquireLeaseAsync(
				"msg-1", "TestHandler", A<TimeSpan>._, A<CancellationToken>._))
			.Returns(new ValueTask<LeaseToken?>(new LeaseToken("test-lease")));

		var recordedOperations = new List<string>();

		using var listener = new MeterListener
		{
			InstrumentPublished = (instrument, l) =>
			{
				if (instrument.Meter.Name == TelemetryInboxStoreDecorator.MeterName)
				{
					l.EnableMeasurementEvents(instrument);
				}
			},
		};
		listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
		{
			foreach (var tag in tags)
			{
				if (tag.Key == OperationTagKey && tag.Value is string operation)
				{
					lock (recordedOperations)
					{
						recordedOperations.Add(operation);
					}
				}
			}
		});
		listener.Start();

		var decorator = (ILeasedInboxStore)new TelemetryInboxStoreDecorator(inner, new global::Tests.Shared.Helpers.TestMeterFactory());

		_ = await decorator.TryAcquireLeaseAsync("msg-1", "TestHandler", TimeSpan.FromMinutes(5), CancellationToken.None);

		recordedOperations.ShouldContain(
			LeaseClaimOperation,
			"the lease acquisition must record its 'try_claim_lease' operation telemetry");
	}
	[Fact]
	public async Task ForwardRetryReceiptsAndRecordBothOperations()
	{
		var inner = A.Fake<IInboxStore>(b => b.Implements<ILeasedInboxStore>());
		var leased = (ILeasedInboxStore)inner;
		var receipt = new InboxRetryLease(new LeaseToken("retry-term"), 7);
		var cutoff = DateTimeOffset.UtcNow.AddMinutes(-1);
		var nextAttemptAt = DateTimeOffset.UtcNow.AddMinutes(2);
		var duration = TimeSpan.FromMinutes(3);
		using var cancellation = new CancellationTokenSource();
		A.CallTo(() => leased.TryAcquireRetryLeaseAsync("retry", "handler", duration, 10, cutoff, cancellation.Token))
			.Returns(new ValueTask<InboxRetryLease?>(receipt));
		A.CallTo(() => leased.FailRetryAsync("retry", "handler", receipt, "failed", nextAttemptAt, cancellation.Token))
			.Returns(new ValueTask<bool>(true));
		var operations = new System.Collections.Concurrent.ConcurrentBag<string>();
		using var listener = new MeterListener
		{
			InstrumentPublished = (instrument, meterListener) =>
			{
				if (instrument.Meter.Name == TelemetryInboxStoreDecorator.MeterName)
				{
					meterListener.EnableMeasurementEvents(instrument);
				}
			},
		};
		listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
		{
			foreach (var tag in tags)
			{
				if (tag.Key == OperationTagKey && tag.Value is string operation)
				{
					operations.Add(operation);
				}
			}
		});
		listener.Start();
		var decorator = new TelemetryInboxStoreDecorator(inner, new global::Tests.Shared.Helpers.TestMeterFactory());

		(await decorator.TryAcquireRetryLeaseAsync("retry", "handler", duration, 10, cutoff, cancellation.Token)).ShouldBe(receipt);
		(await decorator.FailRetryAsync("retry", "handler", receipt, "failed", nextAttemptAt, cancellation.Token)).ShouldBeTrue();

		A.CallTo(() => leased.TryAcquireRetryLeaseAsync("retry", "handler", duration, 10, cutoff, cancellation.Token)).MustHaveHappenedOnceExactly();
		A.CallTo(() => leased.FailRetryAsync("retry", "handler", receipt, "failed", nextAttemptAt, cancellation.Token)).MustHaveHappenedOnceExactly();
		operations.ShouldContain("try_claim_retry_lease");
		operations.ShouldContain("fail_retry_lease");
	}

	[Fact]
	public async Task PreserveExplicitlyDeclinedCapabilitiesThroughNestedDecorators()
	{
		var inner = A.Fake<IInboxStore>(b => b.Implements<ILeasedInboxStore>().Implements<IClaimableInboxStore>()
			.Implements<IProcessingTrackingInboxStore>().Implements<IBackoffSchedulableInboxStore>().Implements<IInboxStoreCapabilities>());
		var meterFactory = new global::Tests.Shared.Helpers.TestMeterFactory();
		var decorator = new TelemetryInboxStoreDecorator(new TelemetryInboxStoreDecorator(inner, meterFactory), meterFactory);

		decorator.SupportsClaim.ShouldBeFalse();
		decorator.SupportsLeasedClaim.ShouldBeFalse();
		decorator.SupportsProcessingTracking.ShouldBeFalse();
		decorator.SupportsBackoffScheduling.ShouldBeFalse();
		await Should.ThrowAsync<NotSupportedException>(async () =>
			await decorator.TryAcquireRetryLeaseAsync("retry", "handler", TimeSpan.FromMinutes(1), 3, DateTimeOffset.UtcNow, CancellationToken.None));
		A.CallTo(() => ((ILeasedInboxStore)inner).TryAcquireRetryLeaseAsync(A<string>._, A<string>._,
			A<TimeSpan>._, A<int>._, A<DateTimeOffset>._, A<CancellationToken>._)).MustNotHaveHappened();
		await Should.ThrowAsync<NotSupportedException>(async () =>
			await decorator.TryAcquireRecoveryLeaseAsync("recovery", "handler", TimeSpan.FromMinutes(1), DateTimeOffset.UtcNow, CancellationToken.None));
		await Should.ThrowAsync<NotSupportedException>(async () =>
			await decorator.RecordRecoveryDispositionAsync("recovery", "handler", new InboxRetryLease(new LeaseToken("term"), 3),
				InboxRecoveryDisposition.DeadLetterAcknowledged, false, "acknowledged", CancellationToken.None));
		A.CallTo(() => ((ILeasedInboxStore)inner).TryAcquireRecoveryLeaseAsync(A<string>._, A<string>._,
			A<TimeSpan>._, A<DateTimeOffset>._, A<CancellationToken>._)).MustNotHaveHappened();
		A.CallTo(() => ((ILeasedInboxStore)inner).RecordRecoveryDispositionAsync(A<string>._, A<string>._,
			A<InboxRetryLease>._, A<InboxRecoveryDisposition>._, A<bool>._, A<string>._, A<CancellationToken>._)).MustNotHaveHappened();
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task ForwardRecoveryOwnershipTenantAndAccountingWithoutChangingTheOutcome(bool applied)
	{
		var inner = A.Fake<IInboxStore>(b => b.Implements<ILeasedInboxStore>().Implements<IInboxStoreAdmin>());
		var leased = (ILeasedInboxStore)inner;
		var admin = (IInboxStoreAdmin)inner;
		var receipt = new InboxRetryLease(new LeaseToken("recovery-term"), int.MaxValue);
		var tenant = KeyedTenantPartition.Scoped("stored-tenant");
		var cutoff = DateTimeOffset.UtcNow.AddMinutes(-1);
		var duration = TimeSpan.FromMinutes(2);
		using var cancellation = new CancellationTokenSource();
		InboxEntry[] entries = [new() { MessageId = "recovery", HandlerType = "handler", TenantId = tenant.TenantId }];
		A.CallTo(() => admin.GetAllTenantsRecoveryEntriesAsync(cutoff, 17, cancellation.Token))
			.Returns(new ValueTask<IEnumerable<InboxEntry>>(entries));
		A.CallTo(() => leased.TryAcquireRecoveryLeaseAsync("recovery", "handler", duration, cutoff, cancellation.Token))
			.Returns(new ValueTask<InboxRetryLease?>(receipt));
		A.CallTo(() => leased.RecordRecoveryDispositionAsync("recovery", "handler", receipt,
				InboxRecoveryDisposition.DeadLetterAcknowledged, false, "acknowledged", cancellation.Token))
			.Returns(new ValueTask<bool>(applied));
		A.CallTo(() => admin.RecordRecoveryDispositionAsync(tenant, "recovery", "handler", 8,
				InboxRecoveryDisposition.Discarded, true, "discarded", cancellation.Token))
			.Returns(new ValueTask<bool>(applied));
		var decorator = new TelemetryInboxStoreDecorator(inner, new global::Tests.Shared.Helpers.TestMeterFactory());
		using var ambient = TenantContextHolder.BeginScope("different-ambient-tenant");

		(await decorator.GetAllTenantsRecoveryEntriesAsync(cutoff, 17, cancellation.Token)).ShouldBeSameAs(entries);
		(await decorator.TryAcquireRecoveryLeaseAsync("recovery", "handler", duration, cutoff, cancellation.Token)).ShouldBe(receipt);
		(await decorator.RecordRecoveryDispositionAsync("recovery", "handler", receipt,
			InboxRecoveryDisposition.DeadLetterAcknowledged, false, "acknowledged", cancellation.Token)).ShouldBe(applied);
		(await decorator.RecordRecoveryDispositionAsync(tenant, "recovery", "handler", 8,
			InboxRecoveryDisposition.Discarded, true, "discarded", cancellation.Token)).ShouldBe(applied);

		A.CallTo(() => admin.GetAllTenantsRecoveryEntriesAsync(cutoff, 17, cancellation.Token)).MustHaveHappenedOnceExactly();
		A.CallTo(() => leased.TryAcquireRecoveryLeaseAsync("recovery", "handler", duration, cutoff, cancellation.Token)).MustHaveHappenedOnceExactly();
		A.CallTo(() => leased.RecordRecoveryDispositionAsync("recovery", "handler", receipt,
			InboxRecoveryDisposition.DeadLetterAcknowledged, false, "acknowledged", cancellation.Token)).MustHaveHappenedOnceExactly();
		A.CallTo(() => admin.RecordRecoveryDispositionAsync(tenant, "recovery", "handler", 8,
			InboxRecoveryDisposition.Discarded, true, "discarded", cancellation.Token)).MustHaveHappenedOnceExactly();
	}

}
