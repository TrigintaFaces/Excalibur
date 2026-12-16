using System.Collections.Concurrent;
using System.Text;
using Company.DispatchWorker.Handlers;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Excalibur.Dispatch.Serialization;
using Excalibur.Dispatch.Transport.Kafka;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace Company.DispatchWorker.Tests;

public sealed class KafkaWorkerIntegrationShould
{
    private static readonly TimeSpan OperationTimeout = TimeSpan.FromSeconds(30);

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Component", "Transport")]
    [Trait("Pattern", "Configuration")]
    public void RefusePlaintextOptInOutsideDevelopment()
    {
        var failure = Assert.Throws<InvalidOperationException>(() =>
        {
            using var host = global::Program.CreateHostBuilder(
                ["--environment", Environments.Production, "--Kafka:AllowInsecureDevelopment", "true"]).Build();
        });

        Assert.Contains("Kafka:AllowInsecureDevelopment", failure.Message);
        Assert.Contains("Development", failure.Message);
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Development")]
    [Trait("Category", "Unit")]
    [Trait("Component", "Transport")]
    [Trait("Pattern", "Configuration")]
    public void RequireTlsWithoutAnEnabledPlaintextOptIn(string environment)
    {
        // Override the README's optional development environment variable without mutating the
        // process environment shared with other tests. appsettings.json supplies the default false.
        using var host = global::Program.CreateHostBuilder(
            ["--environment", environment, "--Kafka:AllowInsecureDevelopment", "false"]).Build();
        var options = host.Services.GetRequiredService<IOptionsMonitor<KafkaOptions>>().Get("kafka");

        Assert.Equal(SecurityProtocol.Ssl, options.SecurityProtocol);
        Assert.True(options.RequireTls);
    }

    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Component", "Transport")]
    [Trait("Pattern", "EndToEnd")]
    public async Task ProcessAndCommitATypedOrderThroughTheGeneratedHost()
    {
        var bootstrapServers = Environment.GetEnvironmentVariable("EXCALIBUR_KAFKA_BOOTSTRAP_SERVERS");
        Assert.SkipWhen(bootstrapServers is null,
            "Set EXCALIBUR_KAFKA_BOOTSTRAP_SERVERS to run the generated worker against a real development broker.");
        Assert.False(string.IsNullOrWhiteSpace(bootstrapServers), "A configured broker endpoint must not be blank.");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        var suffix = Guid.NewGuid().ToString("N");
        var topic = $"worker-orders-{suffix}";
        var group = $"worker-group-{suffix}";
        var partition = new TopicPartition(topic, new Partition(0));
        using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = bootstrapServers }).Build();
        await admin.CreateTopicsAsync(
            [new global::Confluent.Kafka.Admin.TopicSpecification { Name = topic, NumPartitions = 1, ReplicationFactor = 1 }],
            new CreateTopicsOptions { RequestTimeout = OperationTimeout, OperationTimeout = OperationTimeout })
            .WaitAsync(OperationTimeout, deadline.Token);

        var order = new OrderCreatedEvent(Guid.NewGuid(), "integration-product", 3);
        using var logs = new HandlerCompletionObserver(order.OrderId);
        var host = global::Program.CreateHostBuilder(
            ["--environment", Environments.Development,
             "--Kafka:BootstrapServers", bootstrapServers!,
             "--Kafka:Topic", topic,
             "--Kafka:GroupId", group,
             "--Kafka:AllowInsecureDevelopment", "true"])
            .ConfigureLogging(logging => logging.AddProvider(logs))
            .Build();
        BackgroundService[] backgroundServices = [];

        try
        {
            var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
            var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var stoppedRegistration = lifetime.ApplicationStopping.Register(() => stopped.TrySetResult());
            await host.StartAsync(deadline.Token).WaitAsync(OperationTimeout, deadline.Token);
            Assert.True(lifetime.ApplicationStarted.IsCancellationRequested, "The generated host must finish startup.");
            backgroundServices = host.Services.GetServices<IHostedService>().OfType<BackgroundService>().ToArray();
            Assert.NotEmpty(backgroundServices);
            AssertRunning(lifetime, logs);

            // The registered payload serializer includes its format byte. Send exactly those bytes,
            // not raw JSON or a manually reconstructed serialization envelope.
            var serializer = host.Services.GetRequiredService<IPayloadSerializer>();
            var payload = serializer.Serialize(order);
            Assert.True(payload.Length > 1);
            Assert.Equal(serializer.GetCurrentSerializerId(), payload[0]);
            using var producer = new ProducerBuilder<string, byte[]>(new ProducerConfig
            {
                BootstrapServers = bootstrapServers,
                MessageTimeoutMs = 30000,
            }).Build();
            // This observer never subscribes, assigns, consumes or commits; it only reads the
            // worker group's broker offset, so it cannot satisfy the commit assertion itself.
            using var observer = new ConsumerBuilder<string, byte[]>(new ConsumerConfig
            {
                BootstrapServers = bootstrapServers,
                GroupId = group,
                EnableAutoCommit = false,
                EnableAutoOffsetStore = false,
            }).Build();
            var produced = await producer.ProduceAsync(partition, new Message<string, byte[]>
            {
                Key = order.OrderId.ToString("N"),
                Value = payload,
                Headers = new Headers
                {
                    new Header("message-type", Encoding.UTF8.GetBytes("orders.created.v1")),
                    new Header("message-id", Encoding.UTF8.GetBytes(Guid.NewGuid().ToString("N"))),
                },
            }, deadline.Token).WaitAsync(OperationTimeout, deadline.Token);
            Assert.Equal(PersistenceStatus.Persisted, produced.Status);
            Assert.Equal(partition, produced.TopicPartition);

            _ = await Task.WhenAny(logs.CompletedOrder, stopped.Task)
                .WaitAsync(OperationTimeout, deadline.Token);
            AssertRunning(lifetime, logs);
            Assert.Equal(order.OrderId, await logs.CompletedOrder.WaitAsync(OperationTimeout, deadline.Token));

            using var commitDeadline = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            commitDeadline.CancelAfter(OperationTimeout);
            var expectedOffset = produced.Offset.Value + 1;
            while (true)
            {
                commitDeadline.Token.ThrowIfCancellationRequested();
                AssertRunning(lifetime, logs);
                var committed = observer.Committed([partition], TimeSpan.FromSeconds(5)).Single();
                Assert.True(committed.Offset.Value <= expectedOffset,
                    $"Unexpected commit {committed.Offset.Value}; expected exactly {expectedOffset}.");
                if (committed.Offset.Value == expectedOffset)
                {
                    break;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(100), commitDeadline.Token);
            }

            AssertRunning(lifetime, logs);
        }
        finally
        {
            // Both successful processing and failed assertions must cleanly stop the actual host.
            // Use a fresh shutdown budget even if the test's operation deadline expired.
            using var shutdown = new CancellationTokenSource(OperationTimeout);
            try
            {
                await host.StopAsync(shutdown.Token).WaitAsync(OperationTimeout, CancellationToken.None);
                Assert.False(shutdown.IsCancellationRequested, "The generated host must drain before its shutdown budget expires.");
                foreach (var service in backgroundServices)
                {
                    var execution = service.ExecuteTask;
                    Assert.NotNull(execution);
                    Assert.True(execution.IsCompleted, $"{service.GetType().Name} did not finish during host shutdown.");
                    Assert.False(execution.IsFaulted,
                        $"{service.GetType().Name} faulted: {execution.Exception}" + Environment.NewLine + logs.Errors);
                }
            }
            finally
            {
                await ((IAsyncDisposable)host).DisposeAsync().AsTask().WaitAsync(OperationTimeout, CancellationToken.None);
            }
        }
    }

    private static void AssertRunning(IHostApplicationLifetime lifetime, HandlerCompletionObserver logs) =>
        Assert.False(lifetime.ApplicationStopping.IsCancellationRequested,
            "The generated host stopped before the test requested shutdown." + Environment.NewLine + logs.Errors);

    private sealed class HandlerCompletionObserver(Guid expectedOrderId) : ILoggerProvider
    {
        private readonly Guid _expectedOrderId = expectedOrderId;
        private readonly TaskCompletionSource<Guid> _completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ConcurrentQueue<string> _errors = new();

        internal Task<Guid> CompletedOrder => _completed.Task;
        internal string Errors => string.Join(Environment.NewLine, _errors);
        public ILogger CreateLogger(string categoryName) => new ObserverLogger(this, categoryName);
        public void Dispose() { }

        private sealed class ObserverLogger(HandlerCompletionObserver owner, string categoryName) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
                Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (logLevel >= LogLevel.Warning)
                {
                    owner._errors.Enqueue($"{categoryName} [{eventId}]: {formatter(state, exception)} {exception}");
                }

                if (categoryName != typeof(OrderCreatedEventHandler).FullName
                    || state is not IEnumerable<KeyValuePair<string, object?>> properties)
                {
                    return;
                }

                var fields = properties.ToDictionary(pair => pair.Key, pair => pair.Value);
                if (fields.TryGetValue("{OriginalFormat}", out var format)
                    && format is string text && text == "Order {OrderId} processing completed successfully"
                    && fields.TryGetValue("OrderId", out var value) && value is Guid orderId
                    && orderId == owner._expectedOrderId)
                {
                    owner._completed.TrySetResult(orderId);
                }
            }
        }
    }
}
