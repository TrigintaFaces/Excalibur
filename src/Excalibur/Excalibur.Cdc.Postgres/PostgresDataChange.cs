// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


namespace Excalibur.Cdc.Postgres;

/// <summary>
/// Represents a single column change in a Postgres CDC event.
/// </summary>
public sealed class PostgresDataChange
{
	/// <summary>
	/// Gets the name of the column that changed.
	/// </summary>
	public string ColumnName { get; init; } = string.Empty;

	/// <summary>
	/// Gets the Postgres data type of the column.
	/// </summary>
	public string DataType { get; init; } = string.Empty;

	/// <summary>
	/// Gets the value before the change (null for inserts).
	/// </summary>
	public object? OldValue { get; init; }

	/// <summary>
	/// Gets the value after the change (null for deletes).
	/// </summary>
	public object? NewValue { get; init; }

	/// <summary>
	/// Gets a value indicating whether this column is part of the primary key.
	/// </summary>
	public bool IsPrimaryKey { get; init; }

	/// <summary>
	/// Gets a value indicating whether PostgreSQL omitted this column's value because it did not change.
	/// </summary>
	/// <value><see langword="true"/> when the value was not transmitted; otherwise <see langword="false"/>.</value>
	/// <remarks>
	/// <para>
	/// A large value stored out of line is only sent on the replication stream when it CHANGES. When it did
	/// not, the stream carries the column with no value at all -- not null, not the old contents, nothing.
	/// <see cref="NewValue"/> is therefore <see langword="null"/> here, and that null means UNKNOWN rather
	/// than SQL NULL. This flag is what separates the two.
	/// </para>
	/// <para>
	/// <b>An applier must leave the target column untouched when this is set.</b> Writing anything -- the
	/// null, a placeholder, a default -- replaces a value the source still holds, and nothing downstream can
	/// detect that it happened. The column did not change, so there is nothing to apply.
	/// </para>
	/// </remarks>
	public bool IsValueUntransmitted { get; init; }

	/// <summary>
	/// Gets a value indicating whether this column's value actually changed.
	/// </summary>
	/// <value><see langword="true"/> when the value changed; otherwise <see langword="false"/>.</value>
	/// <remarks>
	/// Always <see langword="false"/> when <see cref="IsValueUntransmitted"/> is set, because a value the
	/// stream did not send is a value that did not change -- that is the only reason it was not sent. Without
	/// that term the comparison reads an absent value as different from the old one and reports a change
	/// that did not happen, which is the opposite of the truth and the shape that corrupts a target.
	/// </remarks>
	public bool HasChanged => !IsValueUntransmitted && !Equals(OldValue, NewValue);
}
