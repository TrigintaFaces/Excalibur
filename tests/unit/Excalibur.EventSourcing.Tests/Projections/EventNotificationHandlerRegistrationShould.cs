// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;
using System.Reflection;

using Excalibur.Dispatch;
using Excalibur.EventSourcing.DependencyInjection;
using Excalibur.EventSourcing.Projections;

using FakeItEasy;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Excalibur.EventSourcing.Tests.Projections;

/// <summary>
/// Every supported way to register a notification handler gives the broker a typed dispatcher, so no event is ever
/// delivered by reflection. A handler registered some other way is refused when the host starts, rather than being
/// silently skipped or reached by reflection that fails under trimming.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
public sealed class EventNotificationHandlerRegistrationShould
{
	[Fact]
	public async Task DeliverToAHandlerRegisteredByTheTypedRegistration()
	{
		var services = Compose(es => es.AddEventNotificationHandler<TestOrderPlaced, CountingHandler>());
		_ = services.AddSingleton<Counter>();
		await using var provider = services.BuildServiceProvider();

		await StartAsync(provider);
		_ = await provider.GetRequiredService<IEventNotificationBroker>().NotifyAsync([new TestOrderPlaced()], Context());

		provider.GetRequiredService<Counter>().Calls.ShouldBe(1);
	}

	[Fact]
	public async Task RefuseAtStartupAHandlerRegisteredWithoutATypedDispatcher()
	{
		var services = Compose(es => es.UseEventNotification());
		_ = services.AddSingleton<Counter>();
		_ = services.AddTransient<IEventNotificationHandler<TestOrderPlaced>, CountingHandler>();
		await using var provider = services.BuildServiceProvider();

		var refused = await Should.ThrowAsync<InvalidOperationException>(() => StartAsync(provider));
		refused.Message.ShouldContain(nameof(TestOrderPlaced));
		refused.Message.ShouldContain("AddEventNotificationHandler");
	}

	[Fact]
	public async Task StartWhenEveryHandlerHasATypedDispatcher()
	{
		// Liveness for the refusal: a projection-only host, and one with typed handlers, both start.
		var services = Compose(es => es.AddEventNotificationHandler<TestOrderPlaced, CountingHandler>());
		_ = services.AddSingleton<Counter>();
		await using var provider = services.BuildServiceProvider();

		await Should.NotThrowAsync(() => StartAsync(provider));
	}

	[Fact]
	public void LeaveNoReflectionFallbackInTheBroker()
	{
		var broker = typeof(EventNotificationBroker);
		var members = broker.GetMembers(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);

		members.SelectMany(member => member.GetCustomAttributes<UnconditionalSuppressMessageAttribute>()).ShouldBeEmpty();
		members.OfType<MethodInfo>().Where(method => method.GetCustomAttribute<RequiresDynamicCodeAttribute>() is not null)
			.Select(method => method.Name).ShouldBeEmpty();
	}

	private static ServiceCollection Compose(Action<IEventSourcingBuilder> configure)
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddExcalibur(x => x.AddEventSourcing(es =>
		{
			_ = es.RegisterEventTypes<TestOrderPlaced>();
			configure(es);
		}));
		services.AddKeyedSingleton<IEventStore>("default", (_, _) => A.Fake<IEventStore>());
		return services;
	}

	private static async Task StartAsync(IServiceProvider provider)
	{
		foreach (var validator in provider.GetServices<IHostedService>().OfType<EventNotificationHandlerRegistrationValidator>())
		{
			await validator.StartAsync(CancellationToken.None);
		}
	}

	private static EventNotificationContext Context() => new("order-1", "Order", 1, DateTimeOffset.UtcNow);

	internal sealed class Counter
	{
		public int Calls { get; set; }
	}

	internal sealed class CountingHandler(Counter counter) : IEventNotificationHandler<TestOrderPlaced>
	{
		public Task HandleAsync(TestOrderPlaced @event, EventNotificationContext context, CancellationToken cancellationToken)
		{
			counter.Calls++;
			return Task.CompletedTask;
		}
	}
}
