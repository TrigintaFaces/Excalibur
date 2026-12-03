// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Cdc.Postgres;

namespace Excalibur.Data.Tests.Postgres.Cdc;

[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Core)]
public sealed class PostgresDataChangeShould
{
	[Fact]
	public void HaveDefaultValues()
	{
		var change = new PostgresDataChange();

		change.ColumnName.ShouldBe(string.Empty);
		change.DataType.ShouldBe(string.Empty);
		change.OldValue.ShouldBeNull();
		change.NewValue.ShouldBeNull();
		change.IsPrimaryKey.ShouldBeFalse();
	}

	[Fact]
	public void DetectChangedValues()
	{
		var change = new PostgresDataChange
		{
			OldValue = "old",
			NewValue = "new"
		};

		change.HasChanged.ShouldBeTrue();
	}

	[Fact]
	public void DetectUnchangedValues()
	{
		var change = new PostgresDataChange
		{
			OldValue = "same",
			NewValue = "same"
		};

		change.HasChanged.ShouldBeFalse();
	}

	[Fact]
	public void DetectChangeFromNull()
	{
		var change = new PostgresDataChange
		{
			OldValue = null,
			NewValue = "new"
		};

		change.HasChanged.ShouldBeTrue();
	}

	[Fact]
	public void DetectChangeToNull()
	{
		var change = new PostgresDataChange
		{
			OldValue = "old",
			NewValue = null
		};

		change.HasChanged.ShouldBeTrue();
	}

	[Fact]
	public void DetectBothNullAsUnchanged()
	{
		var change = new PostgresDataChange
		{
			OldValue = null,
			NewValue = null
		};

		change.HasChanged.ShouldBeFalse();
	}

	[Fact]
	public void StoreCustomValues()
	{
		var change = new PostgresDataChange
		{
			ColumnName = "order_id",
			DataType = "int4",
			OldValue = 1,
			NewValue = 2,
			IsPrimaryKey = true
		};

		change.ColumnName.ShouldBe("order_id");
		change.DataType.ShouldBe("int4");
		change.OldValue.ShouldBe(1);
		change.NewValue.ShouldBe(2);
		change.IsPrimaryKey.ShouldBeTrue();
	}

	/// <summary>
	/// SAFETY: a value PostgreSQL did not transmit is not a change, and must not be applied.
	/// </summary>
	/// <remarks>
	/// A large out-of-line value is only sent on the replication stream when it CHANGES, so a column
	/// arriving with no value did not change. This previously carried the literal string "&lt;TOASTED&gt;"
	/// as the new value and reported HasChanged as true -- so an applier wrote ten characters of our own
	/// placeholder over a value the source still held, and nothing downstream could detect it.
	/// </remarks>
	[Fact]
	public void NotReportAChangeWhenPostgresDidNotTransmitTheValue()
	{
		var change = new PostgresDataChange
		{
			ColumnName = "document_body",
			OldValue = "the large value the source still holds",
			NewValue = null,
			IsValueUntransmitted = true,
		};

		change.HasChanged.ShouldBeFalse(
			"PostgreSQL omits a large out-of-line value precisely when it did NOT change, so reporting a "
			+ "change here tells an applier to overwrite a value the source still holds.");
	}

	/// <summary>
	/// LIVENESS: a real transition TO SQL NULL is still a change.
	/// </summary>
	/// <remarks>
	/// Without this arm the safety arm above is satisfied by suppressing every null-valued change, which
	/// would make a column genuinely set to NULL unreplicable. The flag is the only discriminator between
	/// the two, because both arrive with a null value.
	/// </remarks>
	[Fact]
	public void StillReportAChangeWhenAValueWasGenuinelySetToNull()
	{
		var change = new PostgresDataChange
		{
			ColumnName = "document_body",
			OldValue = "something",
			NewValue = null,
			IsValueUntransmitted = false,
		};

		change.HasChanged.ShouldBeTrue(
			"a column the stream DID send, carrying null, was genuinely set to NULL -- suppressing that "
			+ "would make a real transition to null unreplicable.");
	}
}
