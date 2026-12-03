// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0
using System.Text.Json;
using System.Text.Json.Serialization;
using Excalibur.Dispatch;
using Excalibur.Outbox;
using Excalibur.Outbox.InMemory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.EventSourcing.Tests.Implementation;

// Pre-acceptance fault adapter for repository orchestration tests. The hook observes an independent
// test-owned envelope and counts ATTEMPTS, not insertions. Real in-memory preparation owns the actual
// submission. This is not a substitute for durable SQL or post-commit acknowledgement-loss tests.
internal sealed class PreparedOutboxTestBoundary : OutboxStoreDecorator, IOutboxPreparer
{
    private readonly IOutboxPreparer? _preparer;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, IOutboxPreparer> _tenantPreparers = new(StringComparer.Ordinal);
    private PreparedOutboxTestBoundary(IOutboxStore effects, bool tenantPartitioned) : base(effects)
    {
        if (!tenantPartitioned) { _preparer = CreatePreparer(); }
    }

    internal static IOutboxStore Wrap(IOutboxStore effects, bool tenantPartitioned = false) => new PreparedOutboxTestBoundary(effects, tenantPartitioned);

    private static IOutboxPreparer CreatePreparer()
    {
        var services = new ServiceCollection();
        services.AddSingleton<ILogger<InMemoryOutboxStore>>(NullLogger<InMemoryOutboxStore>.Instance);
        services.AddSingleton(new OutboxMetadataSerialization(options => new PreparedBoundaryJson(options)));
        services.AddInMemoryOutboxStore();
        var provider = services.BuildServiceProvider();
        var store = provider.GetRequiredService<IOutboxStore>();
        return (IOutboxPreparer)store.GetService(typeof(IOutboxPreparer))!;
    }

    public override object? GetService(Type serviceType) => serviceType == typeof(IOutboxPreparer) ? this : base.GetService(serviceType);
    public override ValueTask StageMessageAsync(OutboundMessage message, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("The repository must execute prepared handles, never mutable staging.");

    public async ValueTask<IPreparedOutboxStage> PrepareMessageAsync(OutboundMessage message, DateTimeOffset admissionExpiresAt, CancellationToken cancellationToken)
    {
        var observation = JsonSerializer.SerializeToUtf8Bytes(message, PreparedBoundaryJson.Default.OutboundMessage);
        // Explicit tenant-partitioned test mode models independent physical stores. The normal
        // mode retains the real provider's global message-ID namespace.
        var preparer = _preparer ?? _tenantPreparers.GetOrAdd(message.TenantId!, static _ => CreatePreparer());
        var prepared = await preparer.PrepareMessageAsync(message, admissionExpiresAt, cancellationToken);
        return new Attempt(prepared, observation, Inner);
    }

    private sealed class Attempt(IPreparedOutboxStage prepared, byte[] observation, IOutboxStore effects) : IPreparedOutboxStage
    {
        public string MessageId => prepared.MessageId;
        public string? TenantId => prepared.TenantId;
        public DateTimeOffset AdmissionExpiresAt => prepared.AdmissionExpiresAt;
        public byte[] GetCanonicalWireBytes() => prepared.GetCanonicalWireBytes();
        public async ValueTask<OutboxStageResult> StageAsync(CancellationToken cancellationToken)
        {
            var independent = JsonSerializer.Deserialize(observation, PreparedBoundaryJson.Default.OutboundMessage)!;
            await effects.StageMessageAsync(independent, cancellationToken);
            return await prepared.StageAsync(cancellationToken);
        }
    }
}

[JsonSerializable(typeof(OutboundMessage))]
[JsonSerializable(typeof(Dictionary<string, object>))]
[JsonSerializable(typeof(string))]
internal sealed partial class PreparedBoundaryJson : JsonSerializerContext;
