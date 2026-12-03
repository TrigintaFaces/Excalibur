// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

using Excalibur.Dispatch;

namespace Excalibur.AuditLogging;

/// <summary>
/// Names, within one audit table, the database lock that serialises appends to one chain partition across
/// every process writing to that table.
/// </summary>
/// <remarks>
/// <para>
/// An append reads the head of its chain and then inserts a record naming that head. Those two steps must be
/// one step as seen by every other writer of the same chain, or two writers read the same head and both
/// name it, and the chain forks: a later verification then reports a record removed, inserted or reordered
/// on a log nobody altered. A lock held inside one process cannot give that, because a second application
/// instance holds a different one. This lock is taken in the database, inside the appending transaction, so
/// it is the same lock for every instance and is released by the commit that makes the record visible.
/// </para>
/// <para>
/// The name is a digest of the partition exactly as the store partitions it: the tenant term the row is
/// stored under and the application name with a missing one folded to empty, both compared character for
/// character. The store qualifies it with the table's identity as the database resolves it, so two hosts
/// that spell one table differently still take one lock. Two partitions whose digests collide share a lock
/// and merely wait for each other; no collision can let two writers of one partition proceed together,
/// which is the only direction that matters.
/// </para>
/// </remarks>
internal static class AuditChainLock
{
	/// <summary>Derives the partition's lock name as text.</summary>
	/// <param name="chainTenant">The tenant term the partition's rows are stored under.</param>
	/// <param name="applicationName">The partition's application name, or <see langword="null"/>/empty for none.</param>
	/// <returns>Thirty-two hexadecimal characters.</returns>
	public static string Name(string chainTenant, string? applicationName) =>
		Convert.ToHexString(Digest(chainTenant, applicationName), 0, 16);

	/// <summary>Derives the partition's lock name as a 32-bit key.</summary>
	/// <param name="chainTenant">The tenant term the partition's rows are stored under.</param>
	/// <param name="applicationName">The partition's application name, or <see langword="null"/>/empty for none.</param>
	/// <returns>A key for an engine whose named locks are numbered.</returns>
	public static int Key(string chainTenant, string? applicationName) =>
		BinaryPrimitives.ReadInt32BigEndian(Digest(chainTenant, applicationName));

	private static byte[] Digest(string chainTenant, string? applicationName)
	{
		ArgumentNullException.ThrowIfNull(chainTenant);

		// Composed, not joined: neither term is restricted to a character set, so a bare separator would let
		// one tenant and application spell another partition's input.
		return SHA256.HashData(Encoding.UTF8.GetBytes(
			SegmentedKey.Compose(chainTenant, applicationName ?? string.Empty)));
	}
}
