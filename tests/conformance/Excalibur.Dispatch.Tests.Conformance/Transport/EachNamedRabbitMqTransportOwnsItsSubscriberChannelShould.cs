// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Microsoft.Extensions.DependencyInjection;

using RabbitMQ.Client;

namespace Excalibur.Dispatch.Tests.Conformance.Transport;

/// <summary>
/// Pins that each named RabbitMQ transport registers its OWN subscriber channel, so a per-transport
/// <c>PrefetchCount</c> is not applied process-wide.
/// </summary>
/// <remarks>
/// <para>
/// THE DEFECT. <c>BasicQos</c> is CHANNEL-SCOPED in AMQP. The subscriber is what applies
/// <c>PrefetchCount</c> — it calls <c>BasicQosAsync(prefetchCount: …)</c> — and every named transport's
/// subscriber resolved the same UNKEYED singleton <c>IChannel</c>. So a value advertised and configured
/// per named transport was applied to one shared channel: the last registration to run won, every other
/// transport's setting was silently overwritten, and nothing reported it. A consumer who set a low
/// prefetch on one transport to bound its memory got another transport's value instead.
/// </para>
/// <para>
/// WHY THERE ARE TWO KINDS OF ARM HERE, and the honest limit of each. The registration arms prove the
/// per-transport channel is REGISTERED; they do NOT prove the subscriber uses it, and I know that because
/// I planted the obvious mutant — pointing the subscriber's factory back at the unkeyed channel — and
/// both registration arms stayed GREEN. They assert a proxy. The third arm binds the RESOLVE, which is
/// where the defect actually lived, by reading the registration source: the subscriber's factory must
/// resolve its channel by key, and a bare <c>GetRequiredService&lt;IChannel&gt;()</c> inside it is the
/// defect returning.
/// </para>
/// <para>
/// Observing the prefetch actually in force needs a broker, which is the integration tier. Nothing here
/// proves <c>BasicQos</c> is called with the configured value — only that the channel it is called on is
/// not shared between named transports.
/// </para>
/// <para>
/// The sender has had its own keyed channel all along, for a different reason (publisher confirms). The
/// asymmetry was that the sender was keyed and the subscriber was not, and the subscriber is the one
/// whose setting is channel-scoped.
/// </para>
/// </remarks>
[Trait("Category", "Conformance")]
[Trait("Component", "Transport")]
public sealed class EachNamedRabbitMqTransportOwnsItsSubscriberChannelShould
{
	[Fact]
	public void RegisterADistinctKeyedChannelForEachNamedTransportsSubscriber()
	{
		var services = new ServiceCollection();

		_ = services.AddRabbitMQTransport("orders", b => b.ConnectionString("amqp://conformance-user:conformance-secret@localhost:5672/"));
		_ = services.AddRabbitMQTransport("billing", b => b.ConnectionString("amqp://conformance-user:conformance-secret@localhost:5672/"));

		var channelKeys = services
			.Where(d => d.ServiceType == typeof(IChannel) && d.IsKeyedService)
			.Select(d => d.ServiceKey?.ToString() ?? string.Empty)
			.ToList();

		channelKeys.ShouldContain(
			"orders:subscriber-qos",
			"the 'orders' transport must own the channel its subscriber applies PrefetchCount to. Without "
			+ "a per-transport channel the setting lands on a shared one and whichever transport is "
			+ "registered last silently wins.");

		channelKeys.ShouldContain(
			"billing:subscriber-qos",
			"and so must 'billing' — the defect only shows with more than one named transport, which is "
			+ "why a single-transport arm would pass against the broken registration.");
	}

	[Fact]
	public void KeepTheSendersChannelSeparateFromTheSubscribersOnTheSameTransport()
	{
		// LIVENESS, and not ceremony: the arm above is satisfied by pointing the SENDER at the
		// subscriber's channel too, which would put publisher confirms and consumer QoS on one channel and
		// quietly undo the reason the sender was given its own in the first place.
		var services = new ServiceCollection();

		_ = services.AddRabbitMQTransport("orders", b => b.ConnectionString("amqp://conformance-user:conformance-secret@localhost:5672/"));

		var channelKeys = services
			.Where(d => d.ServiceType == typeof(IChannel) && d.IsKeyedService)
			.Select(d => d.ServiceKey?.ToString() ?? string.Empty)
			.ToList();

		channelKeys.ShouldContain(
			"orders:sender-confirms",
			"the sender's confirms channel must still be its own. It exists so BasicPublishAsync awaits a "
			+ "broker ack; sharing it with the subscriber would mix publisher confirmation tracking into a "
			+ "consume-only channel.");

		channelKeys.Distinct(StringComparer.Ordinal).Count().ShouldBe(
			channelKeys.Count,
			"no two channel registrations for one transport may share a key, or one would replace the "
			+ "other and the asymmetry would return under a different name.");
	}

	/// <summary>
	/// The arm that binds the RESOLVE rather than the registration, and the one the planted mutant proved
	/// was missing.
	/// </summary>
	/// <remarks>
	/// A registration assertion cannot see which channel the subscriber actually asks for: leaving the
	/// keyed registration in place while pointing the factory back at the shared channel keeps every key
	/// present and reintroduces the whole defect. This reads the registration source and requires the
	/// subscriber's factory to resolve by key. It is a source assertion and says so — the structure IS the
	/// requirement here, because the defect was a reachable expression rather than a wrong value.
	/// </remarks>
	[Fact]
	public void ResolveTheSubscribersChannelByKeyRatherThanFromTheSharedRegistration()
	{
		var source = ReadRegistrationSource();
		// THE DECLARATION, not the first occurrence. "RegisterSubscriber(" matches the CALL SITE first,
		// which yielded a one-line window and a failure that looked like the fix was missing.
		var declaration = source.IndexOf("internal static void RegisterSubscriber(", StringComparison.Ordinal);
		declaration.ShouldBeGreaterThan(
			-1,
			"RegisterSubscriber must still exist by that name, or this arm is reading a method that was "
			+ "renamed and would pass over whatever replaced it.");

		var subscriber = source[declaration..];
		var nextMethod = subscriber.IndexOf("private static", 40, StringComparison.Ordinal);
		var body = nextMethod > 0 ? subscriber[..nextMethod] : subscriber;

		body.ShouldContain(
			"GetRequiredKeyedService<IChannel>(subscriberChannelKey)",
			Case.Sensitive,
			"the subscriber must resolve the channel it applies BasicQos to BY KEY. A keyed registration "
			+ "that nothing resolves leaves every assertion about registered keys green while the "
			+ "subscriber is back on the shared channel — which is exactly what a planted mutant did.");

		body.ShouldNotContain(
			"GetRequiredService<IChannel>()",
			Case.Sensitive,
			"a bare unkeyed resolve inside RegisterSubscriber is the defect returning: BasicQos is "
			+ "channel-scoped, so a shared channel makes one transport's PrefetchCount overwrite every "
			+ "other transport's, silently.");
	}

	private static string ReadRegistrationSource()
	{
		// Walk up to the repository root rather than depend on a shared helper this project does not
		// reference. The sentinel is the solution file, so a relocated test still finds the source.
		var dir = new DirectoryInfo(AppContext.BaseDirectory);
		while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Excalibur.sln")))
		{
			dir = dir.Parent;
		}

		dir.ShouldNotBeNull(
			"the repository root must be locatable from the test output directory, or this arm scans "
			+ "nothing and passes vacuously.");

		var path = Path.Combine(
			dir.FullName,
			"src", "Dispatch", "Excalibur.Dispatch.Transport.RabbitMQ",
			"RabbitMQTransportEndpointRegistration.cs");

		File.Exists(path).ShouldBeTrue(
			$"the registration source must be readable at '{path}', or this arm scans nothing and passes "
			+ "vacuously — which is the failure mode it was written because of.");

		return File.ReadAllText(path);
	}
}
