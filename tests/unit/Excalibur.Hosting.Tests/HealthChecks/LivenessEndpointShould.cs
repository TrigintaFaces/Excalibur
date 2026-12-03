// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Net;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Excalibur.Hosting.Tests.HealthChecks;

/// <summary>
/// Liveness answers "is the process alive", never "are my dependencies up".
/// </summary>
/// <remarks>
/// A liveness probe that runs dependency checks turns a database outage into every pod being
/// restarted. Readiness is where a failing dependency must show.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Hosting")]
public sealed class LivenessEndpointShould
{
	[Fact]
	public async Task StayHealthyWhileADependencyCheckFails()
	{
		var builder = WebApplication.CreateBuilder();
		_ = builder.WebHost.UseUrls("http://127.0.0.1:0");
		_ = builder.Services.AddHealthChecks()
			.AddCheck("database", () => HealthCheckResult.Unhealthy("down"));

		await using var app = builder.Build();
#pragma warning disable IL2026, IL3050 // test host, not trimmed
		_ = app.UseExcaliburHealthChecks();
#pragma warning restore IL2026, IL3050
		await app.StartAsync();

		var address = app.Services.GetRequiredService<IServer>()
			.Features.Get<IServerAddressesFeature>()!.Addresses.First();
		using var client = new HttpClient { BaseAddress = new Uri(address) };

		// Readiness reports the failing dependency; this is what proves the check is really registered.
		(await client.GetAsync(new Uri("/.well-known/ready", UriKind.Relative))).StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);

		(await client.GetAsync(new Uri("/.well-known/live", UriKind.Relative))).StatusCode.ShouldBe(HttpStatusCode.OK,
			"liveness must not run dependency checks");

		await app.StopAsync();
	}
}
