// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Globalization;
using System.Security.Cryptography;
using System.Text;

using Excalibur.EventSourcing.Subscriptions;

namespace Excalibur.EventSourcing.Projections;

/// <summary>
/// The names an in-place rebuild records its durable progress and holds its lease under.
/// </summary>
internal static class ProjectionRebuildProgress
{
	/// <summary>
	/// The progress member's key: the projection key qualified by the destination scope, so an unfinished rebuild
	/// of one tenant's partition neither blocks nor is resumed by a rebuild of another's.
	/// </summary>
	internal static string Key(Type projectionType, string scope) =>
		SubscriptionKeys.ProjectionKey(projectionType) + "@" + Hash(scope)[..16];

	/// <summary>
	/// The election resource for one destination partition, bounded in length for every provider. Keyed by the
	/// destination rather than by the progress record, so every rebuild that could clear one destination draws its
	/// fencing token from one counter, which is what makes the tokens comparable at that destination's fence.
	/// </summary>
	internal static string LeaseResource(string identity, string scope) =>
		"excalibur-projection-rebuild:" + Hash(identity + "\n" + scope);

	/// <summary>
	/// A fingerprint unique to one run, so a second run that also found no progress is refused at bind rather
	/// than joining the first.
	/// </summary>
	internal static string RunFingerprint(string identity, string scope, long? epoch)
	{
		var run = Hash(identity + "\n" + scope + "\n" + Guid.NewGuid().ToString("N"));
		// Without an epoch the fingerprint must not carry the marker by chance, or Epoch would read an invented one.
		return epoch is { } token ? EpochMarker + run[..44] + token.ToString("X16", CultureInfo.InvariantCulture)
			: run.StartsWith(EpochMarker, StringComparison.Ordinal) ? "0" + run[1..] : run;
	}

	/// <summary>
	/// The fencing token the run that recorded this progress cleared the destination with, or <see langword="null"/>
	/// when it recorded none. Every page written against this progress is fenced with it, so progress whose clear a newer
	/// clear has undone is refused at the destination instead of being resumed over rows that are gone.
	/// </summary>
	internal static long? Epoch(string fingerprint) =>
		fingerprint.StartsWith(EpochMarker, StringComparison.Ordinal)
			? long.Parse(fingerprint.AsSpan(48), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture)
			: null;

	// The fingerprint stays a 64-character uppercase hexadecimal value: four marker digits, 44 of the run hash, and the
	// sixteen-digit epoch.
	private const string EpochMarker = "FE7C";

	private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
