// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

using Shouldly;

using Xunit;

namespace Excalibur.Saga.Tests.Models;

/// <summary>
/// A completed saga's row is what refuses a redelivered start event: once the purge deletes it, a null load
/// creates fresh state and the completed process runs again. The automatic purge must therefore keep every
/// completed saga for at least the redelivery (dedup) window, and a configuration that purges sooner is
/// refused at startup through the real registration path.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Saga")]
public sealed class SagaRetentionDedupWindowShould
{
	[Fact]
	public void Refuse_at_startup_an_automatic_purge_that_deletes_completed_sagas_inside_the_dedup_window()
	{
		using var provider = Build(o =>
		{
			o.EnableAutomaticCleanup = true;
			o.SagaRetentionPeriod = TimeSpan.FromHours(1);
		});

		var failure = Should.Throw<OptionsValidationException>(() => provider.GetRequiredService<IOptions<SagaOptions>>().Value);
		failure.Message.ShouldContain(nameof(SagaOptions.SagaRetentionPeriod));
	}

	[Fact]
	public void Start_with_the_default_retention_and_automatic_purge()
	{
		using var provider = Build(o => o.EnableAutomaticCleanup = true);

		provider.GetRequiredService<IOptions<SagaOptions>>().Value.EnableAutomaticCleanup.ShouldBeTrue();
	}

	[Fact]
	public void Start_when_the_retention_equals_a_window_the_consumer_lowered_deliberately()
	{
		using var provider = Build(o =>
		{
			o.EnableAutomaticCleanup = true;
			o.CompletedSagaDedupWindow = TimeSpan.FromHours(1);
			o.SagaRetentionPeriod = TimeSpan.FromHours(1);
		});

		provider.GetRequiredService<IOptions<SagaOptions>>().Value.SagaRetentionPeriod.ShouldBe(TimeSpan.FromHours(1));
	}

	[Fact]
	public void Start_with_a_short_retention_when_no_automatic_purge_runs()
	{
		using var provider = Build(o => o.SagaRetentionPeriod = TimeSpan.FromHours(1));

		provider.GetRequiredService<IOptions<SagaOptions>>().Value.EnableAutomaticCleanup.ShouldBeFalse();
	}

	[Fact]
	public void Refuse_a_dedup_window_that_is_not_positive()
	{
		using var provider = Build(o => o.CompletedSagaDedupWindow = TimeSpan.Zero);

		var failure = Should.Throw<OptionsValidationException>(() => provider.GetRequiredService<IOptions<SagaOptions>>().Value);
		failure.Message.ShouldContain(nameof(SagaOptions.CompletedSagaDedupWindow));
	}

	private static ServiceProvider Build(Action<SagaOptions> configure)
	{
		var services = new ServiceCollection();
		_ = services.AddExcaliburSaga();
		_ = services.Configure(configure);
		return services.BuildServiceProvider();
	}
}
