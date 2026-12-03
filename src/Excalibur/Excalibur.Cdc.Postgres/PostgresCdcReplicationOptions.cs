// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


namespace Excalibur.Cdc.Postgres;

/// <summary>
/// Replication configuration options for the Postgres CDC processor.
/// </summary>
public sealed class PostgresCdcReplicationOptions
{
	/// <summary>
	/// Gets or sets a value indicating whether to use binary protocol for logical replication.
	/// </summary>
	/// <value><see langword="true"/> to use binary protocol; otherwise, <see langword="false"/>. Defaults to <see langword="false"/>.</value>
	public bool UseBinaryProtocol { get; set; }

	/// <summary>
	/// Gets or sets a value indicating whether to create the replication slot if it doesn't exist.
	/// </summary>
	/// <value><see langword="true"/> to auto-create the slot; otherwise, <see langword="false"/>. Defaults to <see langword="true"/>.</value>
	/// <remarks>
	/// The slot is created only on a first start, when the processor has no saved position. A slot that is missing
	/// after the processor has saved a position is treated as lost and refused with a
	/// <see cref="CdcStalePositionException"/>, because a slot created then would start at the current write-ahead
	/// log position and skip every change committed while it was missing.
	/// </remarks>
	public bool AutoCreateSlot { get; set; } = true;
}
