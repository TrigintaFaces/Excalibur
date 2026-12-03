// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Compliance.CryptoShredding;
using Excalibur.Dispatch;

using FakeItEasy;

using Microsoft.Extensions.DependencyInjection;

using Tests.Shared.Helpers;

namespace Excalibur.Compliance.Tests.Erasure;

/// <summary>
/// A durable store that can seal a data subject, in a host whose erasures will not use the seal, is named at
/// start-up. The weaker guarantee is never silent.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Compliance")]
public sealed class TheSubjectSealIsNeverSilentlyUnusedShould
{
	private const string Marker = "will not use the seal";

	[Fact]
	public void Say_nothing_when_the_mint_ledger_is_the_store_that_seals()
	{
		var store = SealingStore();

		StartUpWarnings(store, (IKeyMintLedger)store).ShouldBeEmpty(
			"this is the composition in which the seal IS used; a warning here would be noise every host learns to ignore");
	}

	[Fact]
	public void Name_the_store_when_the_mint_ledger_is_registered_apart_from_it()
	{
		var store = SealingStore();
		var apart = A.Fake<IKeyMintLedger>();
		A.CallTo(() => apart.IsDurable).Returns(true);

		StartUpWarnings(store, apart).ShouldHaveSingleItem().ShouldContain("different object");
	}

	[Fact]
	public void Name_the_store_when_a_decorator_hides_the_seal()
	{
		var store = SealingStore();
		var decorator = A.Fake<IErasureStore>();
		A.CallTo(() => decorator.GetService(A<Type>._)).Returns(null);

		StartUpWarnings(decorator, (IKeyMintLedger)store).ShouldHaveSingleItem().ShouldContain("decorator");
	}

	[Fact]
	public void Say_nothing_when_no_store_can_seal()
	{
		var store = A.Fake<IErasureStore>();
		A.CallTo(() => store.GetService(A<Type>._)).Returns(null);
		var ledger = A.Fake<IKeyMintLedger>();
		A.CallTo(() => ledger.IsDurable).Returns(true);

		StartUpWarnings(store, ledger).ShouldBeEmpty();
	}

	// One object that is the erasure store, the seal store and a durable mint ledger, as the shipped SQL stores are.
	private static IErasureStore SealingStore()
	{
		var store = A.Fake<IErasureStore>(options => options
			.Implements<IErasureSubjectSealStore>()
			.Implements<IKeyMintLedger>());
		A.CallTo(() => ((IKeyMintLedger)store).IsDurable).Returns(true);
		A.CallTo(() => store.GetService(typeof(IErasureSubjectSealStore))).Returns(store);
		return store;
	}

	private static IReadOnlyList<string> StartUpWarnings(IErasureStore store, IKeyMintLedger ledger)
	{
		var logger = new CapturingLogger<CryptoShreddingLedgerWiringValidator>();
		using var provider = new ServiceCollection()
			.AddSingleton(store)
			.AddSingleton(ledger)
			.AddSingleton(A.Fake<IKeyDestructionLedger>())
			.BuildServiceProvider();

		new CryptoShreddingLedgerWiringValidator(provider, logger).Validate();

		return [.. logger.Entries.Select(static entry => entry.Message).Where(static message => message.Contains(Marker))];
	}
}
