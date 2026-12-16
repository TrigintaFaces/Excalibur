// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Outbox;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

using Shouldly;

namespace Excalibur.Outbox.Tests.InMemory;

/// <summary>
/// A consumer who registers the in-memory outbox store and configures nothing must be able to stage an
/// integration event. Before the framework supplied a default header-metadata context the store declined
/// the preparation capability, so an event-sourced save of an aggregate that raised an integration event
/// threw on default configuration.
/// </summary>
public sealed class DefaultOutboxHeaderMetadataShould
{
	private static ServiceProvider BuildDefaultHost()
	{
		var services = new ServiceCollection();
		services.AddSingleton<ILogger<global::Excalibur.Outbox.InMemory.InMemoryOutboxStore>>(
			NullLogger<global::Excalibur.Outbox.InMemory.InMemoryOutboxStore>.Instance);
		_ = services.AddInMemoryOutboxStore();
		return services.BuildServiceProvider();
	}

	[Fact]
	public void OfferThePreparationCapabilityOnDefaultConfiguration()
	{
		using var provider = BuildDefaultHost();
		var store = provider.GetRequiredService<IOutboxStore>();

		var preparer = store.GetService(typeof(IOutboxPreparer));

		preparer.ShouldNotBeNull(
			"a consumer who configures nothing must still be able to stage an integration event");
		_ = preparer.ShouldBeAssignableTo<IOutboxPreparer>();
	}

	[Fact]
	public async Task PrepareAMessageWhoseHeaderValuesAreTheScalarsTheFrameworkItselfWrites()
	{
		using var provider = BuildDefaultHost();
		var store = provider.GetRequiredService<IOutboxStore>();
		var preparer = (IOutboxPreparer)store.GetService(typeof(IOutboxPreparer))!;

		var message = new OutboundMessage
		{
			Id = Guid.NewGuid().ToString("N"),
			MessageType = "urn:test:widget-counted",
			Payload = System.Text.Encoding.UTF8.GetBytes("{}"),
			Headers = new Dictionary<string, object>(StringComparer.Ordinal)
			{
				[OutboxHeaderNames.TenantId] = "acme",
				["retryCount"] = 3,
				["enabled"] = true,
			},
		};

		var prepared = await preparer.PrepareMessageAsync(
			message, DateTimeOffset.UtcNow.AddMinutes(5), TestContext.Current.CancellationToken);

		prepared.ShouldNotBeNull();
		prepared.MessageId.ShouldBe(message.Id);
	}
}
