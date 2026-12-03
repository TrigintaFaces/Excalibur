// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace Excalibur.Security;

/// <summary>
/// The default replay store: one process's memory. Replays are refused only within the process that accepted
/// the original, and only while it runs.
/// </summary>
internal sealed class InMemorySignatureReplayStore(TimeProvider timeProvider) : ISignatureReplayStore
{
	private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
	private int _inserts;

	public ValueTask<SignatureReplayClaim> TryClaimAsync(string key, TimeSpan lease, CancellationToken cancellationToken)
	{
		var now = timeProvider.GetUtcNow();
		if ((Interlocked.Increment(ref _inserts) & 0xFF) == 0)
		{
			Prune(now);
		}

		var claim = new Entry(Convert.ToHexString(RandomNumberGenerator.GetBytes(16)), now + lease, Consumed: false);
		while (true)
		{
			if (_entries.TryAdd(key, claim))
			{
				return ValueTask.FromResult(new SignatureReplayClaim(SignatureReplayOutcome.Claimed, claim.Token));
			}

			if (!_entries.TryGetValue(key, out var existing))
			{
				continue;
			}

			if (existing.ExpiresAt > now)
			{
				return ValueTask.FromResult(new SignatureReplayClaim(
					existing.Consumed ? SignatureReplayOutcome.Consumed : SignatureReplayOutcome.InFlight, Token: null));
			}

			// Lapsed: take it over, but only if it is still the entry just read.
			if (_entries.TryUpdate(key, claim, existing))
			{
				return ValueTask.FromResult(new SignatureReplayClaim(SignatureReplayOutcome.Claimed, claim.Token));
			}
		}
	}

	public ValueTask<bool> CompleteAsync(string key, string claimToken, TimeSpan retainFor, CancellationToken cancellationToken)
	{
		var consumed = new Entry(claimToken, timeProvider.GetUtcNow() + retainFor, Consumed: true);
		var overwroteAnother = false;
		_ = _entries.AddOrUpdate(
			key,
			consumed,
			(_, existing) =>
			{
				if (existing.Consumed)
				{
					return existing;
				}

				overwroteAnother = !string.Equals(existing.Token, claimToken, StringComparison.Ordinal);
				return consumed;
			});
		return ValueTask.FromResult(overwroteAnother);
	}

	public ValueTask<bool> ReleaseAsync(string key, string claimToken, CancellationToken cancellationToken) =>
		ValueTask.FromResult(
			_entries.TryGetValue(key, out var existing) &&
			!existing.Consumed &&
			string.Equals(existing.Token, claimToken, StringComparison.Ordinal) &&
			_entries.TryRemove(new KeyValuePair<string, Entry>(key, existing)));

	private void Prune(DateTimeOffset now)
	{
		foreach (var entry in _entries)
		{
			if (entry.Value.ExpiresAt < now)
			{
				_ = _entries.TryRemove(entry);
			}
		}
	}

	private sealed record Entry(string Token, DateTimeOffset ExpiresAt, bool Consumed);
}
