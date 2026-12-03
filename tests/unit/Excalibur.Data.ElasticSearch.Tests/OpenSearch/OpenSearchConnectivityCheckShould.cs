// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Data.OpenSearch;
using Excalibur.Data.OpenSearch.Projections;

using Microsoft.Extensions.Hosting;

namespace Excalibur.Data.Tests.OpenSearch;

/// <summary>
/// The start-up connectivity check answers about reachability for every host shape that has an OpenSearch client to
/// ask, including a host that registered projection stores and nothing else. Hosts are built through the real
/// registrations; the node address is one nothing listens on.
/// </summary>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Data)]
public sealed class OpenSearchConnectivityCheckShould
{
	// Port 1 on the loopback interface: a connection is refused at once, with no name resolution and no wait.
	private const string NothingListens = "http://127.0.0.1:1";

	[Fact]
	public async Task ReportAnUnreachableNode_ForAHostThatRegisteredOnlyProjections()
	{
		using var host = new HostBuilder()
			.ConfigureServices(services => services.AddOpenSearchProjections(NothingListens, projections => projections.Add<Summary>()))
			.Build();

		var failure = await Should.ThrowAsync<InvalidOperationException>(() => host.VerifyOpenSearchConnectivityAsync());

		failure.Message.ShouldContain("not reachable");
		failure.Message.ShouldNotContain("No service for type");
	}

	[Fact]
	public async Task SayThatNoClientIsRegistered_WhenTheHostHasNone()
	{
		using var host = new HostBuilder().Build();

		var failure = await Should.ThrowAsync<InvalidOperationException>(() => host.VerifyOpenSearchConnectivityAsync());

		failure.Message.ShouldContain("No OpenSearch client is registered");
		failure.Message.ShouldNotContain("not reachable", Case.Insensitive, "a host with nothing to ask has not been found unreachable");
	}

	private sealed class Summary
	{
		public string Id { get; set; } = string.Empty;
	}
}
