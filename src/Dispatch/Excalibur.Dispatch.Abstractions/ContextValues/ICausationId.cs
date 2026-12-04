// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


namespace Excalibur.Dispatch;

/// <summary>
/// Represents a causation identifier used to track operations.
/// </summary>
/// <remarks>
/// A causation identifier is the correlation identifier of the operation that caused this one, so it
/// carries the same shape for the same reason — see <see cref="ICorrelationId"/>. Retyping one and not
/// the other would leave causation unable to carry an identifier that correlation can.
/// </remarks>
public interface ICausationId
{
	/// <summary>
	/// Gets or sets the causation identifier value.
	/// </summary>
	/// <value>
	/// The identifier linking the current operation to its cause. Never <see langword="null"/> or empty.
	/// </value>
	string Value { get; set; }
}
