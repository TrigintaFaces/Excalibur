// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Hosting.AwsLambda;
using Excalibur.Dispatch.Hosting.AzureFunctions;
using Excalibur.Dispatch.Hosting.GoogleCloudFunctions;
using Excalibur.Dispatch.Hosting.Serverless.Tests.Bootstrap;
using Excalibur.Dispatch.Messaging;

namespace Excalibur.Dispatch.Hosting.Serverless.Tests;

/// <summary>
/// The hosts read no trigger headers: no trigger's headers ever reached them, so looking a tenant or
/// correlation id up in the context's own property bag and writing it back into that bag carried nothing to
/// dispatch and rewrote the caller's own entries. A host leaves the bag exactly as the caller filled it.
/// </summary>
[Collection("EnvironmentVariableTests")]
[Trait("Category", "Unit")]
[Trait("Component", "Platform")]
public sealed class ServerlessPropertiesUntouchedShould : UnitTestBase
{
	public static TheoryData<string> Hosts => new() { "aws", "azure", "google" };

	[Theory]
	[MemberData(nameof(Hosts))]
	public async Task Leave_the_callers_properties_as_the_caller_set_them(string host)
	{
		var provider = Create(host);
		var correlation = Guid.NewGuid().ToString();
		var properties = new Dictionary<string, object>(StringComparer.Ordinal)
		{
			[WellKnownHeaderNames.CorrelationId] = correlation,
			[WellKnownHeaderNames.TenantId] = "acme",
		};
		var context = A.Fake<IServerlessContext>();
		A.CallTo(() => context.Properties).Returns(properties);
		A.CallTo(() => context.RemainingTime).Returns(TimeSpan.FromMinutes(1));

		var result = await provider.ExecuteAsync(
			"ping",
			context,
			static (input, _, _) => Task.FromResult(input),
			CancellationToken.None);

		// Liveness: the handler ran.
		result.ShouldBe("ping");
		properties[WellKnownHeaderNames.CorrelationId].ShouldBe(correlation);
		properties[WellKnownHeaderNames.TenantId].ShouldBe("acme");
		properties.Count.ShouldBe(2);
	}

	private static IServerlessHostProvider Create(string host) => host switch
	{
		"aws" => new AwsLambdaHostProvider(EnabledTestLogger.Create<AwsLambdaHostProvider>()),
		"azure" => new AzureFunctionsHostProvider(EnabledTestLogger.Create<AzureFunctionsHostProvider>()),
		_ => new GoogleCloudFunctionsHostProvider(EnabledTestLogger.Create<GoogleCloudFunctionsHostProvider>()),
	};
}
