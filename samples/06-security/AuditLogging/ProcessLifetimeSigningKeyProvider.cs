// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

using System.Security.Cryptography;

using Excalibur.AuditLogging;

namespace AuditLoggingSample;

/// <summary>
/// Supplies the key audit records are signed with. This one is generated when the process starts and is
/// gone when it stops, which suits a sample whose audit store is also in memory.
/// </summary>
/// <remarks>
/// A real application returns a key held in a secret manager, and keeps retired keys available by their
/// identifier so that records signed before a rotation still verify. The key must not be stored where the
/// audit records are: tamper-evidence rests on the verifier holding a key the writer of the rows does not.
/// </remarks>
internal sealed class ProcessLifetimeSigningKeyProvider : IAuditSigningKeyProvider
{
	private const string KeyId = "sample";

	private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);

	/// <inheritdoc />
	public ValueTask<(string KeyId, byte[] Key)> GetCurrentSigningKeyAsync(CancellationToken cancellationToken) =>
		ValueTask.FromResult((KeyId, _key));

	/// <inheritdoc />
	public ValueTask<byte[]?> GetSigningKeyAsync(string keyId, CancellationToken cancellationToken) =>
		ValueTask.FromResult(string.Equals(keyId, KeyId, StringComparison.Ordinal) ? _key : null);
}
