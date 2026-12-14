// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Reflection;

using Excalibur.Data.Persistence;

namespace Excalibur.Data.Abstractions.Tests.Abstractions;

/// <summary>
/// <see cref="IPersistenceProvider.InitializeAsync" /> takes a cancellation token and nothing else.
/// Configuration is a construction-time concern, which the contract already said three members above:
/// <see cref="IPersistenceProvider.Name" />'s remarks state the value "is established at construction"
/// and "is readable before <c>InitializeAsync</c>".
/// </summary>
/// <remarks>
/// <para>
/// It used to take an <c>IPersistenceOptions</c>, and the parameter had no agreed meaning across the
/// eleven shipped providers. Two copied fields out of it under a type test with no else branch and a
/// void return, so a consumer passing the DECLARED base type — or any other derived type — reconfigured
/// nothing and got a normal return. Two more rejected <see langword="null" /> while nine accepted it, so
/// the same call was valid against one provider and threw against another. A consumer writing
/// provider-agnostic code against this interface had no way to know which.
/// </para>
/// <para>
/// These arms are a signature lock rather than a behaviour test, deliberately: the defect was that the
/// parameter EXISTED and meant different things to different implementations, so what has to be
/// prevented is its return.
/// </para>
/// <para>
/// They are the WEAKEST of four guards, and that is worth saying so nobody mistakes them for the
/// protection. Reinstating the parameter on the contract was attempted as a mutation and never reached
/// these arms: the build failed three ways first — RS0050 (the signature is marked removed in
/// <c>PublicAPI.Unshipped.txt</c> but present in source), RS0016 (the re-added member is not in the
/// declared API), and CS0419 (the <c>cref</c>s in this interface's own remarks become ambiguous once
/// there are two overloads). Those fire on every build, for everyone, which is a stronger thing than a
/// test.
/// </para>
/// <para>
/// KNOWN GAP, left open deliberately rather than papered over: an individual provider could still ADD a
/// public <c>InitializeAsync(IPersistenceOptions, CancellationToken)</c> of its own, with a baseline
/// entry, and make the silent type-discriminated no-op expressible again on that one provider. An arm
/// for that was written and DELETED, because it was vacuous — it enumerated
/// <c>typeof(IPersistenceProvider).Assembly</c>, which holds no concrete provider, so it found zero
/// types and passed. Proven by asserting the enumeration was non-empty and watching it fail. Checking it
/// honestly needs a project that references all eleven providers, and none does.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
public sealed class PersistenceProviderInitializeContractShould
{
	[Fact]
	public void DeclareExactlyOneInitializeAsyncTakingOnlyACancellationToken()
	{
		var overloads = typeof(IPersistenceProvider)
			.GetMethods(BindingFlags.Public | BindingFlags.Instance)
			.Where(static m => m.Name == nameof(IPersistenceProvider.InitializeAsync))
			.ToArray();

		overloads.Length.ShouldBe(1, "two overloads would put the consumer back to guessing which one configures");

		var parameters = overloads[0].GetParameters();
		parameters.Length.ShouldBe(1);
		parameters[0].ParameterType.ShouldBe(typeof(CancellationToken));
	}

	[Fact]
	public void KeepTheDecoratorBaseInStepWithTheContract()
	{
		// DelegatingPersistenceProvider is the public extension point, so a consumer's decorator overrides
		// this signature. If the base drifted from the interface, their override would stop compiling with
		// no explanation of which of the two shapes is current.
		var method = typeof(DelegatingPersistenceProvider)
			.GetMethod(nameof(IPersistenceProvider.InitializeAsync), BindingFlags.Public | BindingFlags.Instance);

		_ = method.ShouldNotBeNull();

		// IsVirtual alone CANNOT FAIL here, and that is not a style point. An implicit interface
		// implementation is emitted virtual-and-final in IL whether or not the C# says `virtual`, so
		// IsVirtual is true for a sealed-in-practice method too. Found by mutation: dropping `virtual`
		// from the declaration left this arm green. The overridable property is virtual AND NOT final.
		(method.IsVirtual && !method.IsFinal).ShouldBeTrue(
			"a decorator base a consumer cannot override is not an extension point");

		var parameters = method.GetParameters();
		parameters.Length.ShouldBe(1);
		parameters[0].ParameterType.ShouldBe(typeof(CancellationToken));
	}
}
