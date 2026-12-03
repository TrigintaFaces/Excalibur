// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Routing;

namespace Excalibur.Dispatch.Tests.Routing;

/// <summary>
/// Unit tests for <see cref="RoutingDecision"/>.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
public sealed class RoutingDecisionShould
{
	private static readonly IReadOnlyList<string> TwoEndpoints = ["billing-service", "inventory-service"];
	private static readonly IReadOnlyList<string> SingleEndpoint = ["ep1"];
	private static readonly IReadOnlyList<string> AnalyticsEndpoint = ["analytics"];
	private static readonly IReadOnlyList<string> MatchedRulesKafka = ["transport:kafka", "endpoint:analytics"];

	#region Success factory method

	[Fact]
	public void CreateSuccessDecisionWithTransportAndEndpoints()
	{
		// Arrange & Act
		var decision = RoutingDecision.Success("rabbitmq", TwoEndpoints);

		// Assert
		decision.Transport.ShouldBe("rabbitmq");
		decision.Endpoints.Count.ShouldBe(2);
		decision.Endpoints.ShouldContain("billing-service");
		decision.Endpoints.ShouldContain("inventory-service");
		decision.IsSuccess.ShouldBeTrue();
		decision.FailureReason.ShouldBeNull();
	}

	[Fact]
	public void CreateSuccessDecisionWithMatchedRules()
	{
		// Arrange & Act
		var decision = RoutingDecision.Success("kafka", AnalyticsEndpoint, MatchedRulesKafka);

		// Assert
		decision.MatchedRules.Count.ShouldBe(2);
		decision.MatchedRules.ShouldContain("transport:kafka");
		decision.MatchedRules.ShouldContain("endpoint:analytics");
	}

	[Fact]
	public void CreateSuccessDecisionWithEmptyMatchedRulesWhenNull()
	{
		// Arrange & Act
		var decision = RoutingDecision.Success("local", Array.Empty<string>());

		// Assert
		decision.MatchedRules.ShouldBeEmpty();
	}

	[Fact]
	public void CreateSuccessDecisionWithEmptyEndpoints()
	{
		// Arrange & Act
		var decision = RoutingDecision.Success("local", Array.Empty<string>());

		// Assert
		decision.Endpoints.ShouldBeEmpty();
		decision.IsSuccess.ShouldBeTrue();
	}

	[Fact]
	public void ThrowOnNullTransportForSuccess()
	{
		// Act & Assert
		Should.Throw<ArgumentException>(
			() => RoutingDecision.Success(null!, SingleEndpoint));
	}

	[Fact]
	public void ThrowOnEmptyTransportForSuccess()
	{
		// Act & Assert
		Should.Throw<ArgumentException>(
			() => RoutingDecision.Success("", SingleEndpoint));
	}

	[Fact]
	public void ThrowOnWhitespaceTransportForSuccess()
	{
		// Act & Assert
		Should.Throw<ArgumentException>(
			() => RoutingDecision.Success("   ", SingleEndpoint));
	}

	[Fact]
	public void ThrowOnNullEndpointsForSuccess()
	{
		// Act & Assert
		Should.Throw<ArgumentNullException>(
			() => RoutingDecision.Success("local", null!));
	}

	#endregion

	#region Failure factory method

	[Fact]
	public void CreateFailureDecisionWithReason()
	{
		// Arrange & Act
		var decision = RoutingDecision.Failure("No matching routing rules found");

		// Assert
		decision.Transport.ShouldBe(string.Empty);
		decision.Endpoints.ShouldBeEmpty();
		decision.IsSuccess.ShouldBeFalse();
		decision.FailureReason.ShouldBe("No matching routing rules found");
	}

	[Fact]
	public void ThrowOnNullReasonForFailure()
	{
		// Act & Assert
		Should.Throw<ArgumentException>(
			() => RoutingDecision.Failure(null!));
	}

	[Fact]
	public void ThrowOnEmptyReasonForFailure()
	{
		// Act & Assert
		Should.Throw<ArgumentException>(
			() => RoutingDecision.Failure(""));
	}

	[Fact]
	public void ThrowOnWhitespaceReasonForFailure()
	{
		// Act & Assert
		Should.Throw<ArgumentException>(
			() => RoutingDecision.Failure("   "));
	}

	[Fact]
	public void HaveEmptyMatchedRulesOnFailure()
	{
		// Arrange & Act
		var decision = RoutingDecision.Failure("Some error");

		// Assert
		decision.MatchedRules.ShouldBeEmpty();
	}

	#endregion

	#region IsSuccess property

	[Fact]
	public void ReturnTrueForIsSuccessWhenTransportIsSet()
	{
		// Arrange & Act
		var decision = RoutingDecision.Success("rabbitmq", Array.Empty<string>());

		// Assert
		decision.IsSuccess.ShouldBeTrue();
	}

	[Fact]
	public void ReturnFalseForIsSuccessWhenTransportIsEmpty()
	{
		// Arrange & Act
		var decision = RoutingDecision.Failure("reason");

		// Assert
		decision.IsSuccess.ShouldBeFalse();
	}

	#endregion

	#region Record equality

	[Fact]
	public void SupportRecordEquality()
	{
		// Arrange
		var endpoints = new List<string> { "ep1" }.AsReadOnly();
		var rules = new List<string> { "rule1" }.AsReadOnly();

		var decision1 = RoutingDecision.Success("local", endpoints, rules);
		var decision2 = RoutingDecision.Success("local", endpoints, rules);

		// Assert
		decision1.ShouldBe(decision2);
	}

	[Fact]
	public void DetectInequalityWithDifferentTransport()
	{
		// Arrange
		var endpoints = new List<string> { "ep1" }.AsReadOnly();

		var decision1 = RoutingDecision.Success("local", endpoints);
		var decision2 = RoutingDecision.Success("rabbitmq", endpoints);

		// Assert
		decision1.ShouldNotBe(decision2);
	}

	#endregion

	#region Record copying

	[Fact]
	public void CopyUnchanged_WhenClonedWithAnEmptyWithExpression()
	{
		// A with expression can still clone a decision, but it has no member it may assign: the
		// factories are the only way to produce a decision that differs from an existing one.
		var original = RoutingDecision.Success("local", SingleEndpoint);

		var copy = original with { };

		copy.ShouldNotBeSameAs(original);
		copy.ShouldBe(original);
		copy.Transport.ShouldBe("local");
		copy.Endpoints.ShouldContain("ep1");
	}

	#endregion

	#region Each factory produces exactly its own state

	[Fact]
	public void Success_NamesATransportAndCarriesNoFailureReason()
	{
		var decision = RoutingDecision.Success("rabbitmq", SingleEndpoint, ["rule-1"]);

		decision.IsSuccess.ShouldBeTrue();
		decision.Transport.ShouldBe("rabbitmq");
		decision.FailureReason.ShouldBeNull();
		decision.Endpoints.ShouldBe(SingleEndpoint);
		decision.MatchedRules.ShouldBe(["rule-1"]);
	}

	[Fact]
	public void Failure_CarriesAReasonAndNamesNoTransportEndpointOrRule()
	{
		var decision = RoutingDecision.Failure("No matching routing rules found");

		decision.IsSuccess.ShouldBeFalse();
		decision.FailureReason.ShouldBe("No matching routing rules found");
		decision.Transport.ShouldBeEmpty();
		decision.Endpoints.ShouldBeEmpty();
		decision.MatchedRules.ShouldBeEmpty();
	}

	[Fact]
	public void Local_IsASuccessWithNoEndpoints()
	{
		RoutingDecision.Local.IsSuccess.ShouldBeTrue();
		RoutingDecision.Local.Transport.ShouldBe("local");
		RoutingDecision.Local.FailureReason.ShouldBeNull();
		RoutingDecision.Local.Endpoints.ShouldBeEmpty();
	}

	[Theory]
	[InlineData(null)]
	[InlineData("")]
	[InlineData("   ")]
	public void Failure_RefusesAMissingReason(string? reason)
	{
		Should.Throw<ArgumentException>(() => RoutingDecision.Failure(reason!));
	}

	#endregion
}
