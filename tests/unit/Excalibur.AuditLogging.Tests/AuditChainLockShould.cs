// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.AuditLogging.Tests;

/// <summary>
/// The name of the lock that makes an append one step across instances. Two writers of one chain partition
/// must derive one name; that is the whole of its job, and the only direction in which an error forks a chain.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "AuditLogging")]
public sealed class AuditChainLockShould
{
	[Fact]
	public void Give_one_name_to_one_partition_however_often_it_is_asked()
	{
		AuditChainLock.Name("tenant-a", "orders").ShouldBe(AuditChainLock.Name("tenant-a", "orders"));
		AuditChainLock.Key("tenant-a", "orders").ShouldBe(AuditChainLock.Key("tenant-a", "orders"));
	}

	[Fact]
	public void Treat_a_missing_application_and_an_empty_one_as_the_same_partition()
	{
		// The stores fold the two together when they read a chain's head, so the lock must too: two names
		// here would let a record with no application and one with an empty application append to one
		// chain under two locks.
		AuditChainLock.Name("tenant-a", null).ShouldBe(AuditChainLock.Name("tenant-a", string.Empty));
		AuditChainLock.Key("tenant-a", null).ShouldBe(AuditChainLock.Key("tenant-a", string.Empty));
	}

	[Theory]
	[InlineData("tenant-a", "orders", "tenant-b", "orders")]
	[InlineData("tenant-a", "orders", "tenant-a", "Orders")]
	[InlineData("tenant-a", "orders", "tenant-a", "orders ")]
	[InlineData("tenant-a", "orders", "tenant-a", null)]
	[InlineData("ab", "c", "a", "bc")]
	public void Give_different_partitions_different_names(
		string tenant, string? application, string otherTenant, string? otherApplication)
	{
		// Not required for correctness -- partitions sharing a name only wait for each other -- but a
		// name that ignored its inputs would serialise every tenant behind one lock.
		AuditChainLock.Name(tenant, application).ShouldNotBe(AuditChainLock.Name(otherTenant, otherApplication));
	}

	[Fact]
	public void Fit_any_engines_named_lock()
	{
		AuditChainLock.Name(new string('t', 64), new string('a', 256)).Length.ShouldBe(32);
	}
}
