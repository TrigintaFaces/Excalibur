// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Compliance.Erasure;

using System.Security.Cryptography;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Excalibur.Compliance.Tests.Erasure;

/// <summary>
/// A host that cannot run a background service must be able to resolve the erasure trigger and drive the
/// schedule itself.
/// </summary>
/// <remarks>
/// <para>
/// Serverless hosts are a supported deployment for this framework, and the outbox already serves them
/// this way: <c>IOutboxProcessor</c> is public precisely so a function can drain without a
/// <c>BackgroundService</c>. Erasure had the same mechanism and no abstraction to reach it by — the
/// executor interface was internal, so a consumer had to depend on the concrete <c>ErasureService</c>,
/// which they cannot substitute in their own tests and which couples them to our implementation.
/// </para>
/// <para>
/// This resolves through the REAL registration path rather than constructing anything by hand. A WIRE
/// assertion built from test-provided dependencies proves only that the type works when handed its deps;
/// it says nothing about whether the container can produce one, which is the property a serverless
/// consumer actually depends on.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Compliance")]
public sealed class ErasureExecutorIsResolvableShould
{
	[Fact]
	public void Be_resolvable_from_the_registration_a_consumer_writes()
	{
		using var provider = BuildHost();
		using var scope = provider.CreateScope();

		var executor = scope.ServiceProvider.GetService<IErasureExecutor>();

		_ = executor.ShouldNotBeNull(
			"a host without a background service drives the erasure schedule through this abstraction; if "
			+ "the container cannot produce one, that deployment has no trigger it can depend on");
	}

	[Fact]
	public async Task Report_a_failure_for_an_unknown_request_rather_than_throwing()
	{
		// Proves the resolved instance is FUNCTIONAL, not merely constructible. A registration that
		// resolved to something inert would satisfy the arm above and nothing else.
		using var provider = BuildHost();
		using var scope = provider.CreateScope();
		var executor = scope.ServiceProvider.GetRequiredService<IErasureExecutor>();

		var result = await executor
			.ExecuteAsync(Guid.NewGuid(), CancellationToken.None)
			.ConfigureAwait(false);

		_ = result.ShouldNotBeNull();
		result.Success.ShouldBeFalse("no such request exists, so there is nothing to execute");
	}

	/// <summary>The minimum composition a consumer writes to obtain erasure.</summary>
	private static ServiceProvider BuildHost()
	{
		var services = new ServiceCollection();
		_ = services.AddLogging(static b => b.SetMinimumLevel(LogLevel.Warning));

		_ = services.AddGdprErasure(static o => o.Retention.SigningKey = SigningKey);

		// The pepper a deployment supplies from its secret manager; hashing fails closed without one.
		_ = services.Configure<DataSubjectHashingOptions>(static o => o.Pepper = Pepper);

		// Keys in memory are refused by default, because a crypto-shred over keys lost on restart cannot
		// be attested. Declaring it is the documented opt-in, and it keeps this arm free of a container.
		_ = services.Configure<KeyDurabilityOptions>(static o => o.AllowVolatileKeyProvider = true);

		_ = services.AddInMemoryErasureStore();
		_ = services.AddNoLegalHolds();

		return services.BuildServiceProvider();
	}

	// Random per run: a hard-coded key in a tracked file is a secret shape, and these only have to
	// be well-formed, never reproducible.
	private static readonly byte[] SigningKey = RandomNumberGenerator.GetBytes(32);
	private static readonly string Pepper = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
}
