using Excalibur.Dispatch.Validation;
using Excalibur.Dispatch.Middleware;
using Excalibur.Dispatch.Resilience;
using Excalibur.Dispatch.Middleware.Resilience;
using Excalibur.Dispatch.Middleware.Versioning;

using ConfigValidationSeverity = Excalibur.Dispatch.Validation.ValidationSeverity;
using Excalibur.Dispatch.Configuration;

namespace Excalibur.Dispatch.Tests.Messaging.Enums;

[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Core)]
public sealed class MoreEnumsShould
{
	[Fact]
	public void CircuitState_HaveExpectedValues()
	{
		CircuitState.Closed.ShouldBe((CircuitState)0);
		CircuitState.Open.ShouldBe((CircuitState)1);
		CircuitState.HalfOpen.ShouldBe((CircuitState)2);
	}

	// --- Configuration enums ---

	[Fact]
	public void PipelineComplexity_HaveExpectedValues()
	{
		PipelineComplexity.Standard.ShouldBe((PipelineComplexity)0);
		PipelineComplexity.Reduced.ShouldBe((PipelineComplexity)1);
		PipelineComplexity.Minimal.ShouldBe((PipelineComplexity)2);
		PipelineComplexity.Direct.ShouldBe((PipelineComplexity)3);
	}

	[Fact]
	public void ConfigurationValidationSeverity_HaveExpectedValues()
	{
		ConfigValidationSeverity.Info.ShouldBe((ConfigValidationSeverity)0);
		ConfigValidationSeverity.Warning.ShouldBe((ConfigValidationSeverity)1);
		ConfigValidationSeverity.Error!.ShouldBe((ConfigValidationSeverity)2);
	}

	// --- Middleware enums ---

	[Fact]
	public void RateLimitAlgorithm_HaveExpectedValues()
	{
		// Shifted up by one when two divergently-numbered enums were collapsed into
		// Excalibur.Dispatch.Resilience.RateLimitAlgorithm. Zero is now Unknown, so a value nobody set
		// cannot name a real algorithm. The full contract, including the lock that there is only ONE such
		// enum in the framework, lives in RateLimitAlgorithmShould.
		RateLimitAlgorithm.Unknown.ShouldBe((RateLimitAlgorithm)0);
		RateLimitAlgorithm.TokenBucket.ShouldBe((RateLimitAlgorithm)1);
		RateLimitAlgorithm.SlidingWindow.ShouldBe((RateLimitAlgorithm)2);
		RateLimitAlgorithm.FixedWindow.ShouldBe((RateLimitAlgorithm)3);
		RateLimitAlgorithm.Concurrency.ShouldBe((RateLimitAlgorithm)4);
	}

	[Fact]
	public void VersionCompatibilityStatus_HaveExpectedValues()
	{
		VersionCompatibilityStatus.Compatible.ShouldBe((VersionCompatibilityStatus)0);
		VersionCompatibilityStatus.Deprecated.ShouldBe((VersionCompatibilityStatus)1);
		VersionCompatibilityStatus.Incompatible.ShouldBe((VersionCompatibilityStatus)2);
		VersionCompatibilityStatus.Unknown.ShouldBe((VersionCompatibilityStatus)3);
	}
}
