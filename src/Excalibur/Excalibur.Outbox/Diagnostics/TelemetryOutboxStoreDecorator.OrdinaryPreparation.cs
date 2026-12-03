// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Diagnostics;

namespace Excalibur.Outbox.Diagnostics;

internal sealed partial class TelemetryOutboxStoreDecorator
{
    private sealed class MeasuredOrdinaryPreparation(IOutboxPreparer inner, TelemetryOutboxStoreDecorator owner) : IOutboxPreparer
    {
        public async ValueTask<IPreparedOutboxStage> PrepareMessageAsync(OutboundMessage message,
            DateTimeOffset admissionExpiresAt, CancellationToken cancellationToken)
        {
            var prepared = await inner.PrepareMessageAsync(message, admissionExpiresAt, cancellationToken).ConfigureAwait(false);
            return new MeasuredOrdinaryStage(prepared, owner);
        }
    }

    private sealed class MeasuredOrdinaryStage(IPreparedOutboxStage inner, TelemetryOutboxStoreDecorator owner) : IPreparedOutboxStage
    {
        public string MessageId => inner.MessageId;
        public string? TenantId => inner.TenantId;
        public DateTimeOffset AdmissionExpiresAt => inner.AdmissionExpiresAt;
        public byte[] GetCanonicalWireBytes() => inner.GetCanonicalWireBytes();

        public async ValueTask<OutboxStageResult> StageAsync(CancellationToken cancellationToken)
        {
            var watch = ValueStopwatch.StartNew();
            var result = await inner.StageAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                owner.RecordOperation("prepared_stage", result == OutboxStageResult.Staged ? 1 : 0,
                    watch.Elapsed.TotalMilliseconds);
            }
            catch (Exception)
            {
                // A consumer metric listener must not replace the provider's established outcome.
                // In particular, a committed submission must never become an apparent failure here.
            }

            return result;
        }
    }
}
