// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;
using System.Reflection;

using Excalibur.Dispatch;
using Excalibur.Domain.Model;
using Excalibur.EventSourcing.Implementation;
using Excalibur.EventSourcing.Snapshots;

namespace Excalibur.EventSourcing.Tests.Abstractions;

/// <summary>
/// The repository's public members carry no warning suppression: with the trim analyzer on, the build of
/// this package compiles them without one, so an AOT consumer is never told the path is safe while it is not.
/// The snapshot-strategy contract, a version or size comparison, carries no reflection requirement.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
[Trait("Feature", "AOT")]
public sealed class RepositoryTrimWarningsAreNotHiddenShould
{
	[Fact]
	public void SuppressNoTrimOrAotWarningOnAnyRepositoryMember()
	{
		var members = typeof(EventSourcedRepository<,>)
			.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);

		members.Where(m => m.GetCustomAttributes<UnconditionalSuppressMessageAttribute>().Any())
			.Select(m => m.Name).ShouldBeEmpty();
	}

	[Fact]
	public void KeepTheSnapshotStrategyContractFreeOfReflectionRequirements()
	{
		var method = typeof(ISnapshotStrategy).GetMethod(nameof(ISnapshotStrategy.ShouldCreateSnapshot))!;

		method.GetCustomAttributes<RequiresUnreferencedCodeAttribute>().ShouldBeEmpty();
		method.GetCustomAttributes<RequiresDynamicCodeAttribute>().ShouldBeEmpty();
	}

	// The size strategy measures the snapshot payload directly, so it decides without a serializer: below the
	// threshold it declines, above it it snapshots.
	[Theory]
	[InlineData(10, false)]
	[InlineData(11, true)]
	public void DecideOnTheSnapshotPayloadSize(int payloadBytes, bool expected)
	{
		var strategy = new SizeBasedSnapshotStrategy(maxSizeInBytes: 10);

		strategy.ShouldCreateSnapshot(new Sized(payloadBytes)).ShouldBe(expected);
	}

	[MessageName("Sized")]
	private sealed class Sized(int bytes) : AggregateRoot<string>("s-1")
	{
		public override ISnapshot CreateSnapshot() => Snapshot.Create(Id, Version, new byte[bytes], AggregateType);
		protected override bool ApplyEventInternal(IDomainEvent @event) => true;
	}
}
