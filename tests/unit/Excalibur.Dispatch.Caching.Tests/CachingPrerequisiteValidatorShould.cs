// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0
#pragma warning disable IL2026, IL3050 // Suppress for test - RequiresUnreferencedCode/RequiresDynamicCode

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Caching.Tests;

/// <summary>
/// A distributed <see cref="CacheMode" /> with no <c>IDistributedCache</c> registered is refused at
/// startup rather than served from process memory in silence.
/// </summary>
/// <remarks>
/// The safety arms below are worth little on their own: a validator that refused every configuration
/// would satisfy all of them. The liveness arms are what make them mean something — a registered
/// provider, and in-process mode, must both still start. Measured before this validator existed:
/// CacheMode.Distributed with no provider resolved IDistributedCache as null, cached in process, and
/// reported nothing, so every instance of a multi-instance deployment held its own copy.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Caching")]
public sealed class CachingPrerequisiteValidatorShould
{
	[Theory]
	[InlineData(CacheMode.Distributed)]
	[InlineData(CacheMode.Hybrid)]
	public void Refuse_a_distributed_mode_with_no_registered_provider(CacheMode mode)
	{
		using var provider = Build(mode, withDistributedProvider: false);

		var validator = Single(provider);

		var error = Should.Throw<InvalidOperationException>(validator.Validate);
		error.Message.ShouldContain(mode.ToString());
		// The message must name both remedies, or it tells a consumer they are wrong without telling
		// them what to do about it.
		error.Message.ShouldContain("IDistributedCache");
		error.Message.ShouldContain("CacheMode.Memory");
	}

	[Theory]
	[InlineData(CacheMode.Distributed)]
	[InlineData(CacheMode.Hybrid)]
	public void Admit_a_distributed_mode_when_a_provider_is_registered(CacheMode mode)
	{
		using var provider = Build(mode, withDistributedProvider: true);

		Should.NotThrow(Single(provider).Validate);
	}

	[Fact]
	public void Admit_in_process_mode_with_no_provider()
	{
		using var provider = Build(CacheMode.Memory, withDistributedProvider: false);

		Should.NotThrow(Single(provider).Validate);
	}

	[Fact]
	public void Admit_a_distributed_mode_when_caching_is_switched_off()
	{
		// Enabled=false makes no promise to keep, so a missing provider is not a misconfiguration.
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddDispatchCaching(options =>
		{
			options.Enabled = false;
			options.CacheMode = CacheMode.Distributed;
		});

		using var provider = services.BuildServiceProvider();

		Should.NotThrow(Single(provider).Validate);
	}

	private static ServiceProvider Build(CacheMode mode, bool withDistributedProvider)
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();

		if (withDistributedProvider)
		{
			// Any IDistributedCache satisfies the prerequisite; the in-memory one keeps this a unit test.
			_ = services.AddDistributedMemoryCache();
		}

		_ = services.AddDispatchCaching(options =>
		{
			options.Enabled = true;
			options.CacheMode = mode;
		});

		return services.BuildServiceProvider();
	}

	private static IStartupPrerequisiteValidator Single(IServiceProvider provider) =>
		provider.GetServices<IStartupPrerequisiteValidator>()
			.Single(static v => v.GetType().Name == "CachingPrerequisiteValidator");
}
