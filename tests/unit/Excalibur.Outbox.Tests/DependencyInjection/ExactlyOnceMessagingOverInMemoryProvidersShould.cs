// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Outbox.InMemory;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Excalibur.Outbox.Tests.DependencyInjection;

/// <summary>
/// The exactly-once registration that takes no store types, composed over stores registered by real provider
/// methods. The in-memory outbox store has no public constructor, so this is the only way to compose it.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Outbox")]
public sealed class ExactlyOnceMessagingOverInMemoryProvidersShould
{
	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public void PassStartUpValidationAndResolveBothProviderStores(bool providersFirst)
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		if (providersFirst)
		{
			_ = services.AddInMemoryOutboxStore();
			_ = services.AddInMemoryInboxStore();
		}

		_ = services.AddExactlyOnceMessaging();
		if (!providersFirst)
		{
			_ = services.AddInMemoryOutboxStore();
			_ = services.AddInMemoryInboxStore();
		}

		using var provider = services.BuildServiceProvider();

		provider.GetRequiredService<IStartupValidator>().Validate();
		_ = provider.GetRequiredKeyedService<IOutboxStore>("default").ShouldBeOfType<InMemoryOutboxStore>();
		provider.GetRequiredKeyedService<IInboxStore>("default").GetType().Name.ShouldBe("InMemoryInboxStore");
	}

	[Fact]
	public void RefuseStartWhenOnlyTheInboxProviderIsRegistered()
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddInMemoryInboxStore();
		_ = services.AddExactlyOnceMessaging();
		using var provider = services.BuildServiceProvider();

		var refusal = Should.Throw<Exception>(() => provider.GetRequiredService<IStartupValidator>().Validate());

		refusal.ToString().ShouldContain("No outbox store is registered");
	}

	[Fact]
	public void RefuseStartWhenOnlyTheOutboxProviderIsRegistered()
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddInMemoryOutboxStore();
		_ = services.AddExactlyOnceMessaging();
		using var provider = services.BuildServiceProvider();

		var refusal = Should.Throw<Exception>(() => provider.GetRequiredService<IStartupValidator>().Validate());

		refusal.ToString().ShouldContain("No inbox store is registered");
	}
}
