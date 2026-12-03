// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Data.CloudNative;

/// <summary>
/// Thrown by a change-feed subscription that has stopped because another reader advanced its checkpoint.
/// </summary>
/// <remarks>
/// <para>
/// A subscription that checkpoints with a compare-and-set states the checkpoint it believes is stored each
/// time it advances. When the store holds something else, another reader of the same subscription has
/// moved the checkpoint, and this reader no longer holds the current position. It stops instead of
/// overwriting, because overwriting would move the checkpoint backwards.
/// </para>
/// <para>
/// The page this reader had just delivered was probably also delivered by the other reader, so handlers
/// must be idempotent. Catch this exception to treat it as "another instance is active"; start the
/// subscription again (or create a new one) to resume from the stored checkpoint.
/// </para>
/// </remarks>
public sealed class ChangeFeedCheckpointSupersededException : InvalidOperationException
{
	/// <summary>
	/// Initializes a new instance of the <see cref="ChangeFeedCheckpointSupersededException"/> class.
	/// </summary>
	public ChangeFeedCheckpointSupersededException()
		: base("Another reader advanced this change-feed checkpoint, so this subscription has stopped.")
	{
	}

	/// <summary>
	/// Initializes a new instance of the <see cref="ChangeFeedCheckpointSupersededException"/> class with a message.
	/// </summary>
	/// <param name="message">The message that describes the error.</param>
	public ChangeFeedCheckpointSupersededException(string message)
		: base(message)
	{
	}

	/// <summary>
	/// Initializes a new instance of the <see cref="ChangeFeedCheckpointSupersededException"/> class with a
	/// message and the exception that caused it.
	/// </summary>
	/// <param name="message">The message that describes the error.</param>
	/// <param name="innerException">The exception that caused this one.</param>
	public ChangeFeedCheckpointSupersededException(string message, Exception? innerException)
		: base(message, innerException)
	{
	}

	/// <summary>
	/// Initializes a new instance of the <see cref="ChangeFeedCheckpointSupersededException"/> class for the
	/// checkpoint that was superseded.
	/// </summary>
	/// <param name="message">The message that describes the error.</param>
	/// <param name="checkpointKey">The key under which the subscription stores its checkpoint.</param>
	public ChangeFeedCheckpointSupersededException(string message, string checkpointKey)
		: base(message) =>
		CheckpointKey = checkpointKey;

	/// <summary>
	/// Gets the key under which the stopped subscription stores its checkpoint.
	/// </summary>
	/// <value>
	/// The checkpoint key, shared by every reader of the same subscription, or <see langword="null"/> when
	/// the exception was not created for a specific checkpoint.
	/// </value>
	public string? CheckpointKey { get; }
}
