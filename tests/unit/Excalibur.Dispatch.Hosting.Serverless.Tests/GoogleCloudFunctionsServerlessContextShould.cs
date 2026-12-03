// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Hosting.GoogleCloudFunctions;

using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Dispatch.Hosting.Serverless.Tests;

[Collection("EnvironmentVariableTests")]
[Trait("Category", "Unit")]
[Trait("Component", "Platform")]
public sealed class GoogleCloudFunctionsServerlessContextShould : UnitTestBase
{
	[Fact]
	public void ResolveIdentityMetadataFromEnvironment()
	{
		Environment.SetEnvironmentVariable("FUNCTION_NAME", "orders-handler");
		Environment.SetEnvironmentVariable("K_REVISION", "rev-4");
		Environment.SetEnvironmentVariable("GOOGLE_CLOUD_PROJECT", "proj-123");
		Environment.SetEnvironmentVariable("GOOGLE_CLOUD_REGION", "europe-west1");

		using var sut = new GoogleCloudFunctionsServerlessContext(new object(), NullLogger.Instance);

		sut.FunctionName.ShouldBe("orders-handler");
		sut.FunctionVersion.ShouldBe("rev-4");
		sut.AccountId.ShouldBe("proj-123");
		sut.Region.ShouldBe("europe-west1");
		sut.CloudProvider.ShouldBe("Google Cloud");
		sut.Platform.ShouldBe(ServerlessPlatform.GoogleCloudFunctions);
		sut.InvokedFunctionArn.ShouldBe("projects/proj-123/locations/europe-west1/functions/orders-handler");
	}

	[Fact]
	public void FallBackWhenProjectOrRegionAreMissing()
	{
		Environment.SetEnvironmentVariable("FUNCTION_NAME", "orders-handler");
		Environment.SetEnvironmentVariable("GOOGLE_CLOUD_PROJECT", null);
		Environment.SetEnvironmentVariable("GOOGLE_CLOUD_REGION", null);
		Environment.SetEnvironmentVariable("FUNCTION_REGION", "us-central2");

		using var sut = new GoogleCloudFunctionsServerlessContext(new object(), NullLogger.Instance);

		sut.Region.ShouldBe("us-central2");
		sut.AccountId.ShouldBe("unknown");
		sut.InvokedFunctionArn.ShouldBe("projects/unknown/locations/us-central2/functions/orders-handler");
	}

	[Theory]
	[InlineData("1024", 1024)]
	[InlineData(null, 256)]
	public void ResolveMemoryLimitFromEnvironment(string? memory, int expected)
	{
		Environment.SetEnvironmentVariable("FUNCTION_MEMORY_MB", memory);
		using var sut = new GoogleCloudFunctionsServerlessContext(new object(), NullLogger.Instance);

		sut.MemoryLimitInMB.ShouldBe(expected);
	}

	[Fact]
	public void RequestId_IsTheRequestsOwnIdentifier_NotAProcessWideVariable()
	{
		// An environment variable is process-wide, so every invocation the instance serves would share it.
		Environment.SetEnvironmentVariable("FUNCTION_EXECUTION_ID", "exec-abc");
		try
		{
			var first = new Microsoft.AspNetCore.Http.DefaultHttpContext { TraceIdentifier = "req-1" };
			var second = new Microsoft.AspNetCore.Http.DefaultHttpContext { TraceIdentifier = "req-2" };

			using var a = new GoogleCloudFunctionsServerlessContext(first, NullLogger.Instance);
			using var b = new GoogleCloudFunctionsServerlessContext(second, NullLogger.Instance);

			a.RequestId.ShouldBe("req-1");
			b.RequestId.ShouldBe("req-2");
		}
		finally
		{
			Environment.SetEnvironmentVariable("FUNCTION_EXECUTION_ID", null);
		}
	}

	[Fact]
	public void RequestId_IsStableAcrossReads_AndDistinctPerInvocation_WithoutAnHttpRequest()
	{
		using var a = new GoogleCloudFunctionsServerlessContext(new object(), NullLogger.Instance);
		using var b = new GoogleCloudFunctionsServerlessContext(new object(), NullLogger.Instance);

		a.RequestId.ShouldBe(a.RequestId);
		a.RequestId.ShouldNotBe(b.RequestId);
	}

	[Fact]
	public async Task RemainingTime_Decreases_BecauseTheDeadlineIsCapturedOnce()
	{
		using var sut = new GoogleCloudFunctionsServerlessContext(new object(), NullLogger.Instance);

		var deadline = sut.ExecutionDeadline;
		var before = sut.RemainingTime;
		await Task.Delay(250);
		var after = sut.RemainingTime;

		sut.ExecutionDeadline.ShouldBe(deadline);
		(before - after).ShouldBeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(200));
	}

	[Fact]
	public void ExecutionDeadline_ReflectTimeoutConfiguration()
	{
		Environment.SetEnvironmentVariable("FUNCTION_TIMEOUT_SEC", "120");
		using var configured = new GoogleCloudFunctionsServerlessContext(new object(), NullLogger.Instance);
		var configuredDelta = configured.ExecutionDeadline - DateTimeOffset.UtcNow;
		configuredDelta.ShouldBeGreaterThan(TimeSpan.FromSeconds(110));

		Environment.SetEnvironmentVariable("FUNCTION_TIMEOUT_SEC", null);
		using var fallback = new GoogleCloudFunctionsServerlessContext(new object(), NullLogger.Instance);
		var fallbackDelta = fallback.ExecutionDeadline - DateTimeOffset.UtcNow;
		fallbackDelta.ShouldBeGreaterThan(TimeSpan.FromSeconds(55));
	}

	[Fact]
	public void BuildLogGroupAndStreamValues()
	{
		Environment.SetEnvironmentVariable("GOOGLE_CLOUD_PROJECT", "proj-123");
		Environment.SetEnvironmentVariable("FUNCTION_NAME", "orders-handler");

		using var sut = new GoogleCloudFunctionsServerlessContext(new object(), NullLogger.Instance);

		sut.LogGroupName.ShouldContain("projects/proj-123/logs/cloudfunctions");
		sut.LogStreamName.ShouldContain("orders-handler-");
	}
}