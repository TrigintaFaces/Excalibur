// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

using Excalibur.Dispatch;

namespace Excalibur.Cdc.Firestore;

/// <summary>
/// In-memory state store for Firestore CDC position tracking.
/// </summary>
/// <remarks>
/// This implementation is intended for testing and development.
/// Positions are not persisted and will be lost when the process exits.
/// </remarks>
internal sealed class InMemoryFirestoreCdcStateStore : IFirestoreCdcStateStore
{
	private readonly ConcurrentDictionary<string, FirestoreCdcStateEntry> _positions = new();
	private volatile bool _disposed;

	/// <inheritdoc/>
	public Task<FirestoreCdcPosition?> GetPositionAsync(
		string processorName,
		CancellationToken cancellationToken)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		ArgumentException.ThrowIfNullOrWhiteSpace(processorName);

		if (!_positions.TryGetValue(processorName, out var entry))
		{
			return Task.FromResult<FirestoreCdcPosition?>(null);
		}

		if (!FirestoreCdcPosition.TryFromBase64(entry.PositionData, out var position))
		{
			return Task.FromResult<FirestoreCdcPosition?>(null);
		}

		return Task.FromResult(position);
	}

	/// <inheritdoc/>
	/// <remarks>
	/// The write is unconditional -- no watermark guard -- so it always reports
	/// <see cref="CdcPositionSaveOutcome.Advanced"/>.
	/// </remarks>
	public Task<CdcPositionSaveOutcome> SavePositionAsync(
		string processorName,
		FirestoreCdcPosition position,
		CancellationToken cancellationToken)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		ArgumentException.ThrowIfNullOrWhiteSpace(processorName);
		ArgumentNullException.ThrowIfNull(position);

		var entry = new FirestoreCdcStateEntry
		{
			ProcessorName = processorName,
			PositionData = position.ToBase64(),
			UpdatedAt = DateTimeOffset.UtcNow,
			EventCount = 0,
		};

		_positions[processorName] = entry;
		return Task.FromResult(CdcPositionSaveOutcome.Advanced);
	}

	/// <inheritdoc/>
	public Task<bool> DeletePositionAsync(
		string consumerId,
		CancellationToken cancellationToken)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		ArgumentException.ThrowIfNullOrWhiteSpace(consumerId);

		// Report whether a checkpoint was actually removed. The shared contract uses this bool to
		// distinguish "removed one" from "there was none", and a caller branching on it gets a wrong
		// answer from any provider that hardcodes true.
		return Task.FromResult(_positions.TryRemove(consumerId, out _));
	}

	/// <summary>
	/// Gets all stored positions.
	/// </summary>
	/// <returns>A read-only dictionary of processor names to state entries.</returns>
	public IReadOnlyDictionary<string, FirestoreCdcStateEntry> GetAllPositions()
	{
		return _positions;
	}

	/// <summary>
	/// Clears all stored positions.
	/// </summary>
	public void Clear()
	{
		_positions.Clear();
	}

	/// <inheritdoc/>
	async Task<ChangePosition?> ICdcStateStore.GetPositionAsync(string consumerId, CancellationToken cancellationToken) =>
		await GetPositionAsync(consumerId, cancellationToken).ConfigureAwait(false);

	/// <inheritdoc/>
	async Task<CdcPositionSaveOutcome> ICdcStateStore.SavePositionAsync(string consumerId, ChangePosition position, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(position);

		if (position is not FirestoreCdcPosition firestorePosition)
		{
			firestorePosition = FirestoreCdcPosition.FromBase64(position.ToToken());
		}

		return await SavePositionAsync(consumerId, firestorePosition, cancellationToken).ConfigureAwait(false);
	}

	/// <inheritdoc/>
	/// <inheritdoc/>
	async IAsyncEnumerable<(string ConsumerId, ChangePosition Position)> ICdcStateStore.GetAllPositionsAsync(
		[EnumeratorCancellation] CancellationToken cancellationToken)
	{
		await Task.CompletedTask.ConfigureAwait(false);

		foreach (var kvp in _positions)
		{
			if (FirestoreCdcPosition.TryFromBase64(kvp.Value.PositionData, out var position) && position is not null)
			{
				yield return (kvp.Key, position);
			}
		}
	}

	/// <inheritdoc/>
	public ValueTask DisposeAsync()
	{
		_disposed = true;
		return ValueTask.CompletedTask;
	}

	/// <inheritdoc/>
	public void Dispose()
	{
		_disposed = true;
	}
}
