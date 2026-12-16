// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Security.Cryptography;
using Excalibur.Dispatch;
using Excalibur.Dispatch.Outbox;

namespace Excalibur.Outbox.InMemory;

public sealed partial class InMemoryOutboxStore
{
    private readonly OutboxMetadataWriter? _metadataWriter;
    private readonly Guid _preparationScope = Guid.NewGuid();
    private DateTimeOffset _preparedTimeHighWater;
    private readonly Dictionary<(string Tenant, string Id), PreparedReceipt> _preparedReceipts = [];

    object? IServiceProvider.GetService(Type serviceType)
    {
        ArgumentNullException.ThrowIfNull(serviceType);
        if (serviceType == typeof(IOutboxPreparer))
        {
            return _metadataWriter is not null ? new Preparation(this) : null;
        }
        return serviceType.IsInstanceOfType(this) ? this : null;
    }

    private sealed class Preparation(InMemoryOutboxStore owner) : IOutboxPreparer
    {
        public ValueTask<IPreparedOutboxStage> PrepareMessageAsync(OutboundMessage message,
            DateTimeOffset admissionExpiresAt, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(message);
            ObjectDisposedException.ThrowIf(owner._disposed, owner);
            cancellationToken.ThrowIfCancellationRequested();
            // Admission: a padded tenant identifier is refused, as every persisting provider refuses it.
            TenantId.ThrowIfSurroundingWhitespace(message.TenantId, nameof(message));
            // The owning generated codec runs once, before admission. Persisted header values are
            // independent JsonElements, matching database-backed stores, not arbitrary CLR clones.
            var encodedHeaders = owner._metadataWriter!.Serialize(message.Headers);
            var headers = OutboxHeaderJson.Deserialize(encodedHeaders)
                ?? throw new InvalidOperationException("Prepared headers must encode an object.");
            var frozen = Snapshot(message, headers);
            frozen.TenantId = KeyedTenantPartition.FromStoredValue(frozen.TenantId).TenantId;
            foreach (var transport in frozen.TransportDeliveries)
            {
                if (!string.Equals(transport.MessageId, frozen.Id, StringComparison.Ordinal))
                {
                    throw new ArgumentException("Every prepared transport delivery must belong to the message being submitted.", nameof(message));
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(owner._disposed, owner);
            return ValueTask.FromResult<IPreparedOutboxStage>(new PreparedStage(owner, frozen,
                encodedHeaders, admissionExpiresAt.ToUniversalTime()));
        }
    }

    private sealed record PreparedReceipt(byte[] Digest, DateTimeOffset ExpiresAt);

    // Caller-owned handles retain the full canonical bytes; the bounded store retains only digests.
    private sealed class PreparedStage : IPreparedOutboxStage
    {
        private readonly InMemoryOutboxStore _owner;
        private readonly OutboundMessage _frozen;
        private readonly byte[] _canonical;
        private readonly byte[] _digest;

        internal PreparedStage(InMemoryOutboxStore owner, OutboundMessage frozen, string headers, DateTimeOffset expires)
        {
            _owner = owner;
            _frozen = frozen;
            AdmissionExpiresAt = expires;
            _canonical = EncodePrepared(owner._preparationScope, frozen, headers, expires);
            _digest = SHA256.HashData(_canonical);
        }

        public string MessageId => _frozen.Id;
        public string? TenantId => _frozen.TenantId;
        public DateTimeOffset AdmissionExpiresAt { get; }
        public byte[] GetCanonicalWireBytes() => (byte[])_canonical.Clone();

        public ValueTask<OutboxStageResult> StageAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var key = (TenantId!, MessageId);
            var receipt = new PreparedReceipt(_digest, AdmissionExpiresAt);
            lock (_owner._claimLock)
            {
                ObjectDisposedException.ThrowIf(_owner._disposed, _owner);
                cancellationToken.ThrowIfCancellationRequested();
                if (_owner._preparedReceipts.TryGetValue(key, out var accepted))
                {
                    return ValueTask.FromResult(CryptographicOperations.FixedTimeEquals(accepted.Digest, _digest)
                        ? OutboxStageResult.AlreadyStaged : OutboxStageResult.Conflict);
                }
                var now = _owner.ReadPreparedTime();
                // A custom clock is application code and can reenter this reentrant lock.
                ObjectDisposedException.ThrowIf(_owner._disposed, _owner);
                cancellationToken.ThrowIfCancellationRequested();
                if (_owner._preparedReceipts.TryGetValue(key, out accepted))
                {
                    return ValueTask.FromResult(CryptographicOperations.FixedTimeEquals(accepted.Digest, _digest)
                        ? OutboxStageResult.AlreadyStaged : OutboxStageResult.Conflict);
                }
                if (AdmissionExpiresAt <= now) { return ValueTask.FromResult(OutboxStageResult.AdmissionExpired); }
                if (_owner._messages.TryGetValue(MessageId, out var held))
                {
                    // ROLLBACK-AND-PROBE, in its in-memory form. Nothing has been written yet, so there is
                    // nothing to roll back and the probe IS this read. The answer comes from the row's
                    // OWNER, read from the store, instead of the abstention this used to return -- which
                    // every retry repeated identically, so a reconciler that halts on a refusal halted
                    // here forever and never advanced its checkpoint past this event.
                    //
                    //   same tenant  -> this event IS staged. Its receipt was removed by expiry cleanup,
                    //                   which an unsent row outlives because only a SENT row is purged.
                    //                   Conflict, which a reconciler accepts as evidence the row is there.
                    //   other tenant -> the identity is held by someone else and no retry changes that.
                    //
                    // Both are TERMINAL because the identity and owner of a durable row never change. An
                    // ABSENT row still answers Unknown further down, and that Unknown is correct: the
                    // identity is free, so the next attempt inserts. Transient, not a stall.
                    var heldTenant = KeyedTenantPartition.FromStoredValue(held.TenantId).TenantId;
                    return ValueTask.FromResult(string.Equals(heldTenant, TenantId, StringComparison.Ordinal)
                        ? OutboxStageResult.Conflict
                        : OutboxStageResult.IdentityNotAvailable);
                }
                _owner.CleanupPreparedReceipts(now);
                if (_owner._options.MaxPreparedSubmissions < 1
                    || _owner._preparedReceipts.Count >= _owner._options.MaxPreparedSubmissions)
                {
                    throw new InvalidOperationException("The in-memory outbox prepared-submission receipt capacity is exhausted. Unexpired receipts cannot be evicted.");
                }
                var insertion = Snapshot(_frozen);
                _owner._preparedReceipts.EnsureCapacity(_owner._preparedReceipts.Count + 1);
                _owner._preparedReceipts.Add(key, receipt);
                try
                {
                    // Publish the message last: lock-free readers cannot observe a message without
                    // its witness. No logger or consumer callback runs inside this publication step.
                    if (!_owner.InsertSnapshot(insertion))
                    {
                        _owner._preparedReceipts.Remove(key);
                        return ValueTask.FromResult(OutboxStageResult.Unknown);
                    }
                }
                catch
                {
                    _owner._preparedReceipts.Remove(key);
                    throw;
                }
                return ValueTask.FromResult(OutboxStageResult.Staged);
            }
        }
    }

    private DateTimeOffset ReadPreparedTime()
    {
        var observed = _timeProvider.GetUtcNow();
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (observed > _preparedTimeHighWater) { _preparedTimeHighWater = observed; }
        return _preparedTimeHighWater;
    }

    private void CleanupPreparedReceipts(DateTimeOffset now)
    {
        foreach (var entry in _preparedReceipts)
        {
            if (entry.Value.ExpiresAt < now) { _preparedReceipts.Remove(entry.Key); }
        }
    }

    private static byte[] EncodePrepared(Guid scope, OutboundMessage message, string headers, DateTimeOffset expires)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true);
        Text("InMemoryOutbox/v1/SHA256");
        writer.Write(scope.ToByteArray());
        writer.Write(expires.UtcTicks);
        Text(message.Id); Text(message.MessageType); Text(message.TenantId); Text(headers);
        writer.Write(message.Payload.Length); writer.Write(message.Payload);
        Text(message.Destination); Date(message.CreatedAt); Date(message.ScheduledAt); Date(message.SentAt);
        writer.Write((int)message.Status); writer.Write(message.RetryCount);
        Text(message.LastError); Date(message.LastAttemptAt); Text(message.DispatcherId);
        Text(message.CorrelationId); Text(message.CausationId); writer.Write(message.Priority);
        Text(message.PartitionKey); Text(message.GroupKey); writer.Write(message.SequenceNumber);
        Text(message.TargetTransports); writer.Write(message.IsMultiTransport);
        writer.Write(message.TransportDeliveries.Count);
        foreach (var transport in message.TransportDeliveries)
        {
            Text(transport.Id); Text(transport.MessageId); Text(transport.TransportName); Text(transport.Destination);
            writer.Write((int)transport.Status); Date(transport.CreatedAt); Date(transport.AttemptedAt); Date(transport.SentAt);
            writer.Write(transport.RetryCount); Text(transport.LastError); Text(transport.TransportMetadata);
        }
        writer.Flush();
        return stream.ToArray();

        void Text(string? value)
        {
            writer.Write(value is not null);
            if (value is null) { return; }
            writer.Write(value.Length);
            foreach (var character in value) { writer.Write((ushort)character); }
        }

        void Date(DateTimeOffset? value)
        {
            writer.Write(value.HasValue);
            if (value is not { } date) { return; }
            writer.Write(date.Ticks); writer.Write(date.Offset.Ticks);
        }
    }
}
