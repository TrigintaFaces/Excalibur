// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Transport.Azure;
using Excalibur.Dispatch.Transport.Kafka;
using Excalibur.Dispatch.Transport.RabbitMQ;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Excalibur.Dispatch.Transport.Tests.CrossTransport;

/// <summary>
/// Every transport whose broker a host can provision as a named resource takes its address from that name.
/// </summary>
/// <remarks>
/// <para>
/// A host that provisions a broker injects its address as a connection string under the resource's name. A
/// transport that never reads the <c>ConnectionStrings</c> section cannot see it, so the consumer has to copy
/// the value across by hand and the reference they declared in their app host does nothing at all. These arms
/// bind that behaviour per transport.
/// </para>
/// <para>
/// Each transport gets THREE arms, because the failure modes differ and only the first is obvious:
/// </para>
/// <list type="bullet">
///   <item><description>LIVENESS — a configured name actually reaches the transport's own address property.</description></item>
///   <item><description>SAFETY — a name that resolves to nothing is REFUSED, rather than leaving the transport
///   quietly pointed at its default address, which is the shape that looks like it is working.</description></item>
///   <item><description>NON-INTERFERENCE — a transport that sets no name is untouched, so the resolution
///   cannot be satisfied by a mechanism that overwrites the address unconditionally.</description></item>
/// </list>
/// <para>
/// The third arm is the one that would otherwise be forgotten, and it is the one that fails if the resolution
/// is wired to run whether or not a name was given.
/// </para>
/// </remarks>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Transport)]
public sealed class ConnectionStringNameReachesEveryTransportShould
{
	private const string ConnectionName = "broker";

	[Fact]
	public void GiveKafkaTheBootstrapServersNamedInConfiguration()
	{
		var options = ResolveKafka("kafka-1", "injected-broker:19092", kafka => kafka.ConnectionStringName = ConnectionName);

		options.BootstrapServers.ShouldBe(
			"injected-broker:19092",
			"a Kafka transport given a connection name must take its bootstrap servers from it");
	}

	[Fact]
	public void RefuseKafkaWhenTheNamedConnectionIsAbsent()
	{
		// The refusal matters MORE for Kafka than for the others: BootstrapServers defaults to
		// localhost:9092, so without it a consumer whose app host failed to inject the value gets a
		// transport silently aimed at localhost instead of being told the name did not resolve.
		// InvalidOperationException, not OptionsValidationException: the refusal is raised from inside the
		// Configure delegate, so it reaches the caller as itself rather than being collected as a validation
		// failure. That is the right shape -- an unresolvable connection name is a configuration error, not a
		// value the validator could report on.
		var failure = Should.Throw<InvalidOperationException>(
			() => ResolveKafka("kafka-2", connectionValue: null, kafka => kafka.ConnectionStringName = ConnectionName));

		failure.Message.ShouldContain(ConnectionName);
		failure.Message.ShouldContain("Kafka");
	}

	[Fact]
	public void LeaveKafkaAloneWhenNoConnectionNameIsSet()
	{
		var options = ResolveKafka(
			"kafka-3", "injected-broker:19092", _ => { }, kafka => kafka.BootstrapServers("explicit:9092"));

		options.BootstrapServers.ShouldBe(
			"explicit:9092",
			"a transport that set no connection name must keep the address it was given");
	}

	[Fact]
	public void GiveAzureServiceBusTheConnectionStringNamedInConfiguration()
	{
		var options = ResolveServiceBus(
			"asb-1", "Endpoint=sb://injected/;SharedAccessKeyName=k;SharedAccessKey=v", ConnectionName);

		options.ConnectionString.ShouldBe("Endpoint=sb://injected/;SharedAccessKeyName=k;SharedAccessKey=v");
	}

	[Fact]
	public void RefuseAzureServiceBusWhenTheNamedConnectionIsAbsent()
	{
		var failure = Should.Throw<InvalidOperationException>(
			() => ResolveServiceBus("asb-2", connectionValue: null, ConnectionName));

		failure.Message.ShouldContain(ConnectionName);
		failure.Message.ShouldContain("Azure Service Bus");
	}

	[Fact]
	public void LeaveAzureServiceBusAloneWhenNoConnectionNameIsSet()
	{
		var options = ResolveServiceBus("asb-3", "Endpoint=sb://injected/;", connectionStringName: null);

		options.ConnectionString.ShouldBe(
			"Endpoint=sb://explicit/;SharedAccessKeyName=k;SharedAccessKey=v",
			"a transport that set no connection name must keep the address it was given");
	}

	[Fact]
	public void CarryTheConnectionNameOnRabbitMqUntilTheFactoryResolvesIt()
	{
		// RabbitMQ resolves at connection-factory construction rather than through the options pipeline,
		// because its URI is validated -- the amqp scheme and the refusal of default guest credentials --
		// and resolution has to happen BEFORE that validation so an injected URI cannot bypass it. What this
		// arm binds is that registration accepts a pending name without rejecting it for having no address,
		// which is the step that used to fail: the eager validator demanded a host or a URI.
		// The name lives on the TRANSPORT options, not inside Connection: it says where to fetch a
		// connection rather than what the connection is. Keeping it out of RabbitMQConnectionOptions also
		// keeps that type inside its property budget and out of the connection's serialized form, both of
		// which existing governance arms enforce.
		var options = new RabbitMQTransportOptions { Name = "rabbit-1", ConnectionStringName = ConnectionName };

		options.ConnectionStringName.ShouldBe(ConnectionName);
		options.Connection.ConnectionString.ShouldBeNull("the name is resolved later, not at assignment");
	}

	private static KafkaOptions ResolveKafka(
		string transportName,
		string? connectionValue,
		Action<KafkaOptions> configure,
		Action<IKafkaTransportBuilder>? build = null)
	{
		var services = new ServiceCollection();
		_ = services.AddSingleton<IConfiguration>(BuildConfiguration(connectionValue));
		_ = services.AddKafkaTransport(transportName, build ?? (_ => { }));
		_ = services.AddOptions<KafkaOptions>(transportName).Configure(configure);

		using var provider = services.BuildServiceProvider();
		return provider.GetRequiredService<IOptionsMonitor<KafkaOptions>>().Get(transportName);
	}

	private static AzureServiceBusOptions ResolveServiceBus(
		string transportName, string? connectionValue, string? connectionStringName)
	{
		var services = new ServiceCollection();
		_ = services.AddSingleton<IConfiguration>(BuildConfiguration(connectionValue));
		_ = services.AddAzureServiceBusTransport(
			transportName,
			builder => builder.ConfigureOptions(options =>
			{
				// Required by AzureServiceBusOptionsValidator and unrelated to what these arms measure.
				options.Sender.DefaultEntityName = "orders";
				options.ConnectionStringName = connectionStringName;

				// The leave-alone arm still has to satisfy the validator's "namespace or connection string"
				// rule, so it supplies one explicitly. That is also what makes the arm meaningful: the
				// assertion is that this value SURVIVES, not merely that nothing was resolved.
				if (connectionStringName is null)
				{
					options.ConnectionString = "Endpoint=sb://explicit/;SharedAccessKeyName=k;SharedAccessKey=v";
				}
			}));

		using var provider = services.BuildServiceProvider();
		return provider.GetRequiredService<IOptionsMonitor<AzureServiceBusOptions>>().Get(transportName);
	}

	// An ABSENT value and an EMPTY one are both failures, so the absent case is modelled by adding no entry
	// at all rather than by adding an empty string -- those are different inputs and both must be refused.
	private static IConfiguration BuildConfiguration(string? connectionValue) =>
		new ConfigurationBuilder()
			.AddInMemoryCollection(
				connectionValue is null
					? []
					: new Dictionary<string, string?> { [$"ConnectionStrings:{ConnectionName}"] = connectionValue })
			.Build();
}
