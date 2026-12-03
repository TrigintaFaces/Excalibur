// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.Json;

using Excalibur.Compliance;
using Excalibur.Compliance.Configuration;
using Excalibur.Dispatch;
using Excalibur.EventSourcing.Encryption;

using Microsoft.Extensions.Options;

namespace Excalibur.EventSourcing.Snapshots.Security;

/// <summary>
/// Encrypts a snapshot's whole payload with the host's configured encryption provider, under one configured
/// context bound to the ambient tenant.
/// </summary>
/// <remarks>
/// <para>
/// A snapshot is the aggregate's state as the aggregate serialized it. The framework never sees its members,
/// so there is no personal field to select: the whole payload is encrypted or none of it is.
/// </para>
/// <para>
/// <b>Not keyed per data subject.</b> Destroying a subject's key does not make a snapshot unreadable. An
/// erasure removes a subject's state from the snapshot store by deleting the snapshot.
/// </para>
/// <para>
/// A payload that does not carry the envelope marker is returned as it is, so snapshots stored before
/// encryption was requested still load. Nothing re-encrypts them.
/// </para>
/// </remarks>
internal sealed class ProviderSnapshotEncryptor : ISnapshotEncryptor
{
	private readonly IEncryptionProviderRegistry _registry;
	private readonly IOptions<EncryptionOptions> _options;
	private readonly ITenantContext _tenantContext;

	public ProviderSnapshotEncryptor(
		IEncryptionProviderRegistry registry,
		IOptions<EncryptionOptions> options,
		ITenantContext tenantContext)
	{
		_registry = registry ?? throw new ArgumentNullException(nameof(registry));
		_options = options ?? throw new ArgumentNullException(nameof(options));
		_tenantContext = tenantContext ?? throw new ArgumentNullException(nameof(tenantContext));
	}

	/// <inheritdoc />
	public async ValueTask<byte[]> EncryptAsync(byte[] data, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(data);

		// The two modes that say "write plaintext" are honoured here exactly as the event store honours them.
		if (_options.Value.Mode is EncryptionMode.Disabled or EncryptionMode.DecryptOnlyWritePlaintext)
		{
			return data;
		}

		var encrypted = await _registry.GetPrimary().EncryptAsync(data, CurrentContext(), cancellationToken)
			.ConfigureAwait(false);
		var json = JsonSerializer.SerializeToUtf8Bytes(encrypted, EventSourcingEncryptionJsonContext.Default.EncryptedData);
		var framed = new byte[EncryptedData.MagicBytes.Length + json.Length];
		EncryptedData.MagicBytes.CopyTo(framed.AsSpan());
		json.CopyTo(framed, EncryptedData.MagicBytes.Length);
		return framed;
	}

	/// <inheritdoc />
	public async ValueTask<byte[]> DecryptAsync(byte[] data, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(data);

		if (!EncryptedData.IsFieldEncrypted(data))
		{
			return data;
		}

		var envelope = JsonSerializer.Deserialize(
						   EncryptedData.UnwrapEnvelope(data),
						   EventSourcingEncryptionJsonContext.Default.EncryptedData)
					   ?? throw new EncryptionException(Resources.Encryption_FailedToDeserializeEncryptedDataEnvelope);
		var provider = _registry.FindDecryptionProvider(envelope)
					   ?? throw new EncryptionException(Resources.Encryption_NoProviderCanDecrypt);

		return await provider.DecryptAsync(envelope, CurrentContext(), cancellationToken).ConfigureAwait(false);
	}

	private EncryptionContext CurrentContext() => new()
	{
		Purpose = _options.Value.DefaultPurpose,
		TenantId = _tenantContext.TenantId,
		RequireFipsCompliance = _options.Value.RequireFipsCompliance,
	};
}
