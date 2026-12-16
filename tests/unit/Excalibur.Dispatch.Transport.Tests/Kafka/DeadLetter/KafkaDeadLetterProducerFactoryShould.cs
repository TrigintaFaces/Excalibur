// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Confluent.Kafka;

using Excalibur.Dispatch.Transport;
using Excalibur.Dispatch.Transport.Kafka;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Excalibur.Dispatch.Transport.Tests.Kafka.DeadLetter;

/// <summary>Private writer configuration and native-resource ownership are independent of business publishing.</summary>
[Trait("Category", "Unit")]
[Trait("Component", "Transport")]
[Trait("Pattern", "Transport")]
public sealed class KafkaDeadLetterProducerFactoryShould
{
	[Fact]
	public void ForceConfirmationAfterInheritedSettingsWithoutMutatingThem()
	{
		var connection = new KafkaOptions { BootstrapServers = "dlq.example:9093", SecurityProtocol = SecurityProtocol.Ssl };
		connection.AdditionalConfig["acks"] = "0";
		connection.AdditionalConfig["request.required.acks"] = "1";
		connection.AdditionalConfig["transactional.id"] = "raw-business-transaction";
		connection.AdditionalConfig["delivery.report.only.error"] = "false";
		connection.AdditionalConfig["dotnet.producer.enable.background.poll"] = "false";
		connection.AdditionalConfig["dotnet.producer.enable.delivery.reports"] = "false";
		connection.AdditionalConfig["dotnet.producer.delivery.report.fields"] = "none";
		connection.AdditionalConfig["client.id"] = "configured-client";
		var publishing = new KafkaCloudEventOptions();
		publishing.Producer.EnableTransactions = true;
		publishing.Producer.TransactionalId = "typed-business-transaction";
		publishing.Producer.CompressionType = KafkaCompressionType.Gzip;
		publishing.Producer.RetrySettings.MaxRetryAttempts = 7;
		var original = connection.AdditionalConfig.ToDictionary(static pair => pair.Key, static pair => pair.Value);

		var config = KafkaDeadLetterProducerFactory.BuildConfig(connection, publishing);

		config.Get("acks").ShouldBe("-1");
		config.Get("request.required.acks").ShouldBe("-1");
		config.TransactionalId.ShouldBeNull();
		config.Get("delivery.report.only.error").ShouldBeNull();
		config.EnableBackgroundPoll.ShouldBe(true);
		config.EnableDeliveryReports.ShouldBe(true);
		config.DeliveryReportFields.ShouldBe("status");
		config.BootstrapServers.ShouldBe("dlq.example:9093");
		config.SecurityProtocol.ShouldBe(SecurityProtocol.Ssl);
		config.CompressionType.ShouldBe(CompressionType.Gzip);
		config.MessageSendMaxRetries.ShouldBe(7);
		config.ClientId.ShouldBe("configured-client");
		config.Set("client.id", "private-mutation");
		connection.AdditionalConfig.Count.ShouldBe(original.Count);
		foreach (var setting in original)
		{
			connection.AdditionalConfig[setting.Key].ShouldBe(setting.Value);
		}
		publishing.Producer.EnableTransactions.ShouldBeTrue();
		publishing.Producer.TransactionalId.ShouldBe("typed-business-transaction");
	}

	[Fact]
	public async Task CaptureEachOptionsValueOnceBeforeBuildingAndUseTheCapturedDlqValue()
	{
		var connection = new SingleReadOptions<KafkaOptions>(LocalConnection());
		var publishing = new SingleReadOptions<KafkaCloudEventOptions>(new KafkaCloudEventOptions());
		var deadLetter = new SingleReadOptions<KafkaDeadLetterOptions>(new KafkaDeadLetterOptions { TopicSuffix = ".captured" });
		var native = A.Fake<IProducer<string, byte[]>>();
		A.CallTo(() => native.ProduceAsync("orders.captured", A<Message<string, byte[]>>._, A<CancellationToken>._))
			.Returns(new DeliveryResult<string, byte[]>
			{
				Status = PersistenceStatus.Persisted,
				Topic = "orders.captured",
				Partition = new Partition(0),
				Offset = new Offset(1),
			});
		var builds = 0;
		using (var writer = KafkaDeadLetterProducerFactory.CreateOwned(
			connection, publishing, deadLetter, NullLogger<KafkaDeadLetterProducer>.Instance, _ =>
			{
				connection.Reads.ShouldBe(1);
				publishing.Reads.ShouldBe(1);
				deadLetter.Reads.ShouldBe(1);
				builds++;
				return native;
			}))
		{
			(await writer.ProduceAsync(new TransportMessage { Id = "captured" }, "orders", "test", 1, CancellationToken.None))
				.ShouldBe("orders.captured:0:1");
			A.CallTo(() => native.Dispose()).MustNotHaveHappened();
		}
		builds.ShouldBe(1);
		A.CallTo(() => native.Dispose()).MustHaveHappenedOnceExactly();
	}

	[Theory]
	[InlineData(0)]
	[InlineData(1)]
	[InlineData(2)]
	[InlineData(3)]
	public void RejectMissingDependenciesBeforeBuilding(int missing)
	{
		var builds = 0;
		Should.Throw<ArgumentNullException>(() => KafkaDeadLetterProducerFactory.CreateOwned(
			missing == 0 ? null! : Microsoft.Extensions.Options.Options.Create(LocalConnection()),
			missing == 1 ? null! : Microsoft.Extensions.Options.Options.Create(new KafkaCloudEventOptions()),
			missing == 2 ? null! : Microsoft.Extensions.Options.Options.Create(new KafkaDeadLetterOptions()),
			missing == 3 ? null! : NullLogger<KafkaDeadLetterProducer>.Instance,
			_ => { builds++; return A.Fake<IProducer<string, byte[]>>(); }));
		builds.ShouldBe(0);
	}

	[Fact]
	public void RejectInvalidDeadLetterOptionsBeforeBuilding()
	{
		var builds = 0;
		Should.Throw<OptionsValidationException>(() => KafkaDeadLetterProducerFactory.CreateOwned(
			Microsoft.Extensions.Options.Options.Create(LocalConnection()),
			Microsoft.Extensions.Options.Options.Create(new KafkaCloudEventOptions()),
			Microsoft.Extensions.Options.Options.Create(new KafkaDeadLetterOptions { TopicSuffix = string.Empty }),
			NullLogger<KafkaDeadLetterProducer>.Instance,
			_ => { builds++; return A.Fake<IProducer<string, byte[]>>(); }));
		builds.ShouldBe(0);
	}

	[Theory]
	[InlineData(0)]
	[InlineData(1)]
	[InlineData(2)]
	public void RejectMissingOptionValuesBeforeBuilding(int missing)
	{
		var builds = 0;
		Should.Throw<ArgumentNullException>(() => KafkaDeadLetterProducerFactory.CreateOwned(
			new SingleReadOptions<KafkaOptions>(missing == 0 ? null! : LocalConnection()),
			new SingleReadOptions<KafkaCloudEventOptions>(missing == 1 ? null! : new KafkaCloudEventOptions()),
			new SingleReadOptions<KafkaDeadLetterOptions>(missing == 2 ? null! : new KafkaDeadLetterOptions()),
			NullLogger<KafkaDeadLetterProducer>.Instance,
			_ => { builds++; return A.Fake<IProducer<string, byte[]>>(); }));
		builds.ShouldBe(0);
	}

	[Fact]
	public void PreserveAnOptionsFailureWithoutCreatingANativeClient()
	{
		var options = new SingleReadOptions<KafkaOptions>(LocalConnection());
		_ = options.Value;
		var builds = 0;
		Should.Throw<InvalidOperationException>(() => KafkaDeadLetterProducerFactory.CreateOwned(
			options,
			Microsoft.Extensions.Options.Options.Create(new KafkaCloudEventOptions()),
			Microsoft.Extensions.Options.Options.Create(new KafkaDeadLetterOptions()),
			NullLogger<KafkaDeadLetterProducer>.Instance,
			_ => { builds++; return A.Fake<IProducer<string, byte[]>>(); }))
			.Message.ShouldBe("Options.Value was read twice.");
		builds.ShouldBe(0);
	}

	[Fact]
	public void EnforceTlsBeforeBuilding()
	{
		var builds = 0;
		Should.Throw<TransportSecurityException>(() => KafkaDeadLetterProducerFactory.CreateOwned(
			Microsoft.Extensions.Options.Options.Create(new KafkaOptions()),
			Microsoft.Extensions.Options.Options.Create(new KafkaCloudEventOptions()),
			Microsoft.Extensions.Options.Options.Create(new KafkaDeadLetterOptions()),
			NullLogger<KafkaDeadLetterProducer>.Instance,
			_ => { builds++; return A.Fake<IProducer<string, byte[]>>(); }));
		builds.ShouldBe(0);
	}

	[Fact]
	public void PreserveTheNativeConstructionFailure()
	{
		var failure = new InvalidOperationException("native build failed");
		Should.Throw<InvalidOperationException>(() => CreateOwned(_ => throw failure)).ShouldBeSameAs(failure);
	}

	[Fact]
	public void RefuseAMissingNativeClient()
	{
		Should.Throw<InvalidOperationException>(() => CreateOwned(_ => null!)).Message.ShouldContain("returned no client");
	}

	[Fact]
	public void DisposeAnOwnedClientOnlyOnceEvenWhenItsDisposalThrows()
	{
		var native = A.Fake<IProducer<string, byte[]>>();
		var failure = new InvalidOperationException("native dispose failed");
		A.CallTo(() => native.Dispose()).Throws(failure);
		var writer = CreateOwned(_ => native);
		Should.NotThrow(writer.Dispose);
		writer.Dispose();
		A.CallTo(() => native.Dispose()).MustHaveHappenedOnceExactly();
	}

	[Fact]
	public async Task LeaveABorrowedNativeClientOwnedByItsCaller()
	{
		var native = A.Fake<IProducer<string, byte[]>>();
		using var writer = new KafkaDeadLetterProducer(native,
			Microsoft.Extensions.Options.Options.Create(new KafkaDeadLetterOptions()), NullLogger<KafkaDeadLetterProducer>.Instance);
		writer.Dispose();
		writer.Dispose();
		await Should.ThrowAsync<ObjectDisposedException>(() => writer.ProduceToOriginalTopicAsync(
			new TransportMessage { Id = "disposed" }, "orders", CancellationToken.None));
		A.CallTo(() => native.Dispose()).MustNotHaveHappened();
		A.CallTo(() => native.ProduceAsync(A<string>._, A<Message<string, byte[]>>._, A<CancellationToken>._)).MustNotHaveHappened();
	}

	private static KafkaOptions LocalConnection() => new() { RequireTls = false };

	private static KafkaDeadLetterProducer CreateOwned(Func<ProducerConfig, IProducer<string, byte[]>> build) =>
		KafkaDeadLetterProducerFactory.CreateOwned(
			Microsoft.Extensions.Options.Options.Create(LocalConnection()),
			Microsoft.Extensions.Options.Options.Create(new KafkaCloudEventOptions()),
			Microsoft.Extensions.Options.Options.Create(new KafkaDeadLetterOptions()),
			NullLogger<KafkaDeadLetterProducer>.Instance, build);

	private sealed class SingleReadOptions<T>(T value) : IOptions<T> where T : class
	{
		public int Reads { get; private set; }
		public T Value => ++Reads == 1 ? value : throw new InvalidOperationException("Options.Value was read twice.");
	}
}
