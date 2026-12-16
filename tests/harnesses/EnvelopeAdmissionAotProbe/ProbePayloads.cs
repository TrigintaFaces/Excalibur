// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Serialization;
using Excalibur.Dispatch.Transport;

namespace EnvelopeAdmissionAotProbe;

internal sealed class ProbeSerializer : IPayloadSerializer
{
	private int _deserializations;
	internal int Deserializations => Volatile.Read(ref _deserializations);

	public byte[] Serialize<T>(T value) => SerializeObject(value!, typeof(T));
	public T Deserialize<T>(byte[] data) => (T)DeserializeObject(data, typeof(T));
	public byte GetCurrentSerializerId() => 42;
	public string GetCurrentSerializerName() => "probe-generated-json";

	public byte[] SerializeObject(object value, Type type)
	{
		var info = ProbeJson.Default.GetTypeInfo(type) ?? throw new NotSupportedException(type.FullName);
		var json = JsonSerializer.SerializeToUtf8Bytes(value, info);
		var payload = new byte[json.Length + 1];
		payload[0] = GetCurrentSerializerId();
		json.CopyTo(payload, 1);
		return payload;
	}

	public object DeserializeObject(byte[] data, Type type)
	{
		Interlocked.Increment(ref _deserializations);
		if (data.Length == 0 || data[0] != GetCurrentSerializerId())
		{
			throw new JsonException("The probe payload has no supported serializer marker.");
		}

		var info = ProbeJson.Default.GetTypeInfo(type) ?? throw new NotSupportedException(type.FullName);
		return JsonSerializer.Deserialize(data.AsSpan(1), info) ?? throw new JsonException("The probe payload is null.");
	}
}

internal sealed class ProbeProtector : ITransportPayloadProtector
{
	internal const string Marker = "probe-aes-gcm";
	internal const string UnavailableMarker = "probe-key-unavailable";
	private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
	private int _restorations;
	internal int Restorations => Volatile.Read(ref _restorations);
	internal ConcurrentQueue<string?> RestorationTenants { get; } = new();

	public ValueTask<ProtectedTransportPayload> ProtectAsync(ReadOnlyMemory<byte> payload, IMessageContext context, CancellationToken cancellationToken) =>
		ProtectSendAsync(payload, null, cancellationToken);

	public ValueTask<ProtectedTransportPayload> ProtectSendAsync(ReadOnlyMemory<byte> payload, string? messageType, CancellationToken cancellationToken)
	{
		cancellationToken.ThrowIfCancellationRequested();
		var protectedBytes = new byte[28 + payload.Length];
		RandomNumberGenerator.Fill(protectedBytes.AsSpan(0, 12));
		using var aes = new AesGcm(_key, 16);
		aes.Encrypt(protectedBytes.AsSpan(0, 12), payload.Span, protectedBytes.AsSpan(28), protectedBytes.AsSpan(12, 16));
		return ValueTask.FromResult(new ProtectedTransportPayload(protectedBytes, Marker));
	}

	public ValueTask<ReadOnlyMemory<byte>> UnprotectAsync(ReadOnlyMemory<byte> payload, string marker, string? tenantId, CancellationToken cancellationToken)
	{
		Interlocked.Increment(ref _restorations);
		RestorationTenants.Enqueue(tenantId);
		cancellationToken.ThrowIfCancellationRequested();
		if (marker != Marker)
		{
			throw new InvalidOperationException("The synthetic probe key is unavailable.");
		}

		if (payload.Length < 28)
		{
			throw new InvalidOperationException("The protected probe payload is truncated.");
		}

		var plaintext = new byte[payload.Length - 28];
		using var aes = new AesGcm(_key, 16);
		aes.Decrypt(payload.Span[..12], payload.Span[28..], payload.Span.Slice(12, 16), plaintext);
		return ValueTask.FromResult<ReadOnlyMemory<byte>>(plaintext);
	}
}
