// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Compliance;
using Excalibur.Compliance.Erasure;
using Excalibur.Compliance.Erasure.DependencyInjection;

using FakeItEasy;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

using Tests.Shared.Helpers;

namespace Excalibur.Compliance.Tests.Erasure;

/// <summary>
/// Whether a legal hold is ordered against key destruction decisions is decided by two stores agreeing
/// about a database. These arms bind each way that agreement can be absent to a reason an operator can
/// read, and bind the start-up line that says so.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Compliance")]
public sealed class ErasureHoldOrderingStateShould
{
	private const string Domain = "postgres://DB:5432/erasure";

	[Fact]
	public void BeInForceWhenBothStoresNameTheSameDatabase()
	{
		var state = ErasureHoldOrderingState.Describe(StoreOrderingIn(Domain), HoldsOrderingIn(Domain), out var ordered);

		state.InForce.ShouldBeTrue(state.Reason);
		ordered.ShouldNotBeNull();
	}

	[Fact]
	public void NotBeInForceAndNameBothDatabasesWhenTheyDiffer()
	{
		var state = ErasureHoldOrderingState.Describe(
			StoreOrderingIn(Domain), HoldsOrderingIn("postgres://DB:5432/holds"), out var ordered);

		state.InForce.ShouldBeFalse();
		ordered.ShouldBeNull("a store must not be handed out for ordered staging when nothing orders against it.");
		state.Reason.ShouldContain(Domain);
		state.Reason.ShouldContain("postgres://DB:5432/holds");
	}

	[Fact]
	public void NotBeInForceWhenTheErasureStorePresentsNoOrdering()
	{
		var state = ErasureHoldOrderingState.Describe(StoreOrderingIn(null), HoldsOrderingIn(Domain), out var ordered);

		state.InForce.ShouldBeFalse();
		ordered.ShouldBeNull();
		state.Reason.ShouldContain("erasure store");
	}

	[Fact]
	public void NotBeInForceWhenTheHoldStorePresentsNoOrdering()
	{
		var state = ErasureHoldOrderingState.Describe(StoreOrderingIn(Domain), HoldsOrderingIn(null), out var ordered);

		state.InForce.ShouldBeFalse();
		ordered.ShouldBeNull();
		state.Reason.ShouldContain("legal-hold store");
	}

	[Fact]
	public void NotBeInForceWhenTheLegalHoldServiceIsNotTheFrameworksOwn()
	{
		var state = ErasureHoldOrderingState.Describe(StoreOrderingIn(Domain), A.Fake<ILegalHoldService>(), out var ordered);

		state.InForce.ShouldBeFalse();
		ordered.ShouldBeNull();
		state.Reason.ShouldContain("decorated or replaced");
	}

	[Fact]
	public void HaveNothingToOrderWhenTheDeploymentOperatesNoLegalHolds()
	{
		var state = ErasureHoldOrderingState.Describe(StoreOrderingIn(Domain), new NoLegalHoldsService(), out _);

		state.InForce.ShouldBeFalse();
		state.NothingToOrder.ShouldBeTrue();
	}

	[Fact]
	public async Task SayOnceAtStartUpThatOrderingIsNotInForceAndWhy()
	{
		var log = await StartUpLogAsync(StoreOrderingIn(Domain), HoldsOrderingIn(null));

		log.ShouldHaveSingleItem().ShouldContain("legal-hold store");
	}

	[Fact]
	public async Task SayNothingAtStartUpWhenOrderingIsInForce() =>
		(await StartUpLogAsync(StoreOrderingIn(Domain), HoldsOrderingIn(Domain))).ShouldBeEmpty();

	[Fact]
	public async Task SayNothingAtStartUpWhenTheDeploymentOperatesNoLegalHolds() =>
		(await StartUpLogAsync(StoreOrderingIn(null), new NoLegalHoldsService())).ShouldBeEmpty();

	private static async Task<IReadOnlyList<string>> StartUpLogAsync(IErasureStore store, ILegalHoldService holds)
	{
		var logger = new CapturingLogger<ErasureDiscoverySourceValidator>();
		await using var provider = new ServiceCollection()
			.AddSingleton(store)
			.AddSingleton(holds)
			.BuildServiceProvider();
		var validator = new ErasureDiscoverySourceValidator(
			provider, Microsoft.Extensions.Options.Options.Create(new ErasureOptions { KeyShredOnlyErasure = true }), logger);

		await validator.StartAsync(CancellationToken.None);

		return [.. logger.Entries.Select(static entry => entry.Message).Where(static message => message.Contains("NOT ordered"))];
	}

	private static IErasureStore StoreOrderingIn(string? domain)
	{
		var store = A.Fake<IErasureStore>();

		if (domain is not null)
		{
			var ordered = A.Fake<IHoldOrderedKeyDestructionStore>();
			A.CallTo(() => ordered.OrderingDomain).Returns(domain);
			A.CallTo(() => store.GetService(typeof(IHoldOrderedKeyDestructionStore))).Returns(ordered);
		}
		else
		{
			A.CallTo(() => store.GetService(A<Type>._)).Returns(null);
		}

		return store;
	}

	private static LegalHoldService HoldsOrderingIn(string? domain)
	{
		var holdStore = A.Fake<ILegalHoldStore>();
		A.CallTo(() => holdStore.GetService(typeof(ILegalHoldQueryStore))).Returns(A.Fake<ILegalHoldQueryStore>());

		if (domain is not null)
		{
			var ordering = A.Fake<IErasureHoldOrdering>();
			A.CallTo(() => ordering.OrderingDomain).Returns(domain);
			A.CallTo(() => holdStore.GetService(typeof(IErasureHoldOrdering))).Returns(ordering);
		}
		else
		{
			A.CallTo(() => holdStore.GetService(typeof(IErasureHoldOrdering))).Returns(null);
		}

		return new LegalHoldService(holdStore, TestDataSubjectHasher.Instance, NullLogger<LegalHoldService>.Instance);
	}
}
