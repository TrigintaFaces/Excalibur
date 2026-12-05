// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Outbox.ElasticSearch;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ConsumerTypeJsonAotProbe;

/// <summary>The outbox family whose store and client are built by the package's own registration.</summary>
/// <remarks>
/// This file is the unit of exclusion. The executable that must discriminate a store depending on the
/// package's outbox registration from one that does not is published with ProbeWithoutOutboxRegistration,
/// which removes this file from the compilation -- so that build contains neither the registration call
/// nor the static constructor that reaches it, and the trimmer is never handed an edge to follow. The rest
/// of the probe names nothing in here; it reaches this family only through a delegate that stays null.
/// </remarks>
internal static partial class Probe
{
	// Explicit, so the runtime guarantees this has run before any other Probe static member is touched.
	// A field initializer would leave the type beforefieldinit and the timing unspecified.
	static Probe() => _ownedClientOutbox = OutboxAsync;

	// The store and its client are built by the package's own registration.
	private static async Task OutboxAsync()
	{
		var (_, http, prefix) = Elastic();
		using var httpScope = http;
		var index = prefix + "-outbox";
		var services = new ServiceCollection();
		_ = services.AddSingleton(typeof(ILogger<>), typeof(ConsoleLog<>));
		_ = services.AddExcalibur(builder => builder.AddOutbox(outbox => outbox.UseElasticSearch(elastic =>
			elastic.NodeUri(http.BaseAddress!).IndexName(index))));
		await using var provider = services.BuildServiceProvider();
		await OutboxFamilyAsync("owned client", provider.GetRequiredService<ElasticsearchOutboxStore>(), http, index).ConfigureAwait(false);
	}
}
