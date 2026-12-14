// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Reflection;

using Excalibur.Dispatch.Middleware.Transaction;

using Shouldly;

namespace Excalibur.Dispatch.Messaging.Tests.Messaging.Middleware;

/// <summary>
/// <see cref="ITransactionService"/> is a public extension point: a host supplies its own to run handlers
/// inside its own transaction. These arms are about what such a host can READ from the contract, so they
/// are deliberately written against the public surface by reflection rather than by casting. This test
/// assembly has internal access to the framework, so an arm that simply cast the argument to an internal
/// configuration type would pass here and still leave a real consumer unable to do it.
/// </summary>
public sealed class TransactionServiceContractShould
{
	private static ParameterInfo ConfigurationParameter =>
		typeof(ITransactionService)
			.GetMethod(nameof(ITransactionService.BeginTransactionAsync))!
			.GetParameters()[0];

	/// <summary>
	/// The isolation level the host configured is the whole point of the call. Passing it as
	/// <see cref="object"/> left a consumer's implementation nothing it could read, so it had to ignore the
	/// requested level and pick one — silently, and on a path where the wrong level corrupts data rather
	/// than failing. RED input: a parameter type of <see cref="object"/>, or any type that does not carry
	/// the level.
	/// </summary>
	[Fact]
	public void CarryTheIsolationLevelOnAPublicParameterTypeAConsumerCanRead()
	{
		var parameterType = ConfigurationParameter.ParameterType;

		parameterType.ShouldNotBe(typeof(object),
			"a consumer implementing this interface cannot read an object");
		parameterType.IsPublic.ShouldBeTrue(
			$"{parameterType.Name} is not public, so a consumer cannot name it to read it");

		var isolationLevel = parameterType.GetProperty("IsolationLevel", BindingFlags.Public | BindingFlags.Instance);
		isolationLevel.ShouldNotBeNull(
			$"{parameterType.Name} must expose the requested isolation level to the host's implementation");
		isolationLevel.PropertyType.ShouldBe(typeof(System.Transactions.IsolationLevel),
			"the pipeline resolves the level from TransactionAttribute and TransactionOptions, both of "
			+ "which use the System.Transactions enum; handing the implementation the System.Data one "
			+ "would make it convert between two enums whose members do not correspond by value");
	}

	/// <summary>
	/// The timeout travels with the level: a host that honours one and not the other runs the handler under
	/// a bound nobody asked for.
	/// </summary>
	[Fact]
	public void CarryTheTimeoutOnTheSameParameterType()
	{
		var timeout = ConfigurationParameter.ParameterType
			.GetProperty("Timeout", BindingFlags.Public | BindingFlags.Instance);

		timeout.ShouldNotBeNull("the host's implementation must be able to read the requested timeout");
		timeout.PropertyType.ShouldBe(typeof(TimeSpan));
	}
}
