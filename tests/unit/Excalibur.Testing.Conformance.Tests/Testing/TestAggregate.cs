// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;

using Excalibur.Domain.Model;

namespace Excalibur.Tests.Testing;

/// <summary>
/// Test domain event representing a counter increment.
/// </summary>
[MessageName("Test.TestAggregate.CounterIncremented")]
internal sealed record CounterIncremented : DomainEvent
{

}

/// <summary>
/// Test domain event representing a counter increment by a specific amount.
/// </summary>
[MessageName("Test.CounterIncrementedBy")]
internal sealed record CounterIncrementedBy : DomainEvent
{
	public int Amount { get; init; }

}

/// <summary>
/// Test domain event representing aggregate initialization.
/// </summary>
[MessageName("Test.AggregateInitialized")]
internal sealed record AggregateInitialized : DomainEvent
{
	public string Name { get; init; } = string.Empty;

}

/// <summary>
/// Test aggregate for unit testing AggregateTestFixture.
/// </summary>
[MessageName("TestAggregate")]
internal sealed class TestAggregate : AggregateRoot
{
	public TestAggregate()
	{ }

	public TestAggregate(string id) : base(id)
	{
	}

	public int Counter { get; private set; }
	public string Name { get; private set; } = string.Empty;
	public bool IsInitialized { get; private set; }

	/// <summary>
	/// Increments the counter by 1.
	/// </summary>
	public void Increment()
	{
		RaiseEvent(new CounterIncremented());
	}

	/// <summary>
	/// Increments the counter by a specified amount.
	/// </summary>
	/// <param name="amount">The amount to increment by.</param>
	/// <exception cref="ArgumentException">Thrown when amount is not positive.</exception>
	public void IncrementBy(int amount)
	{
		if (amount <= 0)
		{
			throw new ArgumentException("Amount must be positive", nameof(amount));
		}

		RaiseEvent(new CounterIncrementedBy { Amount = amount });
	}

	/// <summary>
	/// Initializes the aggregate with a name.
	/// </summary>
	/// <param name="name">The name to set.</param>
	/// <exception cref="InvalidOperationException">Thrown when already initialized.</exception>
	public void Initialize(string name)
	{
		if (IsInitialized)
		{
			throw new InvalidOperationException("Aggregate is already initialized");
		}

		RaiseEvent(new AggregateInitialized { Name = name });
	}

	/// <summary>
	/// Does nothing - used for testing no-event scenarios.
	/// </summary>
	public void DoNothing()
	{
		// Intentionally does nothing - no events raised
	}

	protected override bool ApplyEventInternal(IDomainEvent @event)
	{
		switch (@event)
		{
			case CounterIncremented:
				Counter++;
				return true;

			case CounterIncrementedBy e:
				Counter += e.Amount;
				return true;

			case AggregateInitialized e:
				Name = e.Name;
				IsInitialized = true;
				return true;
			default:
				return false;
		}
	}
}
