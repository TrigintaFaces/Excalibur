# Transport DI Registration Patterns

## Transport Providers

Each transport ships two entry points: a `Use*` extension on `IDispatchBuilder` (the fluent path, used
inside `AddDispatch`) and the `Add*Transport` extension on `IServiceCollection` that it delegates to.
Both take the same `Action<T>` configuration delegate, so the builder interface is the contract that
matters.

The five below are the fully-featured transports. Sixteen `Add*Transport` extensions exist in total —
the others are `AddAwsSnsTransport`, `AddAwsEventBridgeTransport`, `AddAzureEventHubsTransport`,
`AddAzureStorageQueueTransport`, `AddEventGridTransport`, `AddCronTimerTransport`,
`AddGrpcTransport`, `AddIbmMqTransport`, `AddInMemoryTransport`, `AddMqttTransport` and
`AddPulsarTransport`.

| Transport | Fluent entry point | Service-collection entry point | Builder |
|-----------|--------------------|-------------------------------|---------|
| RabbitMQ | `UseRabbitMQ()` | `AddRabbitMQTransport()` | `IRabbitMQTransportBuilder` |
| Kafka | `UseKafka()` | `AddKafkaTransport()` | `IKafkaTransportBuilder` |
| Azure Service Bus | `UseAzureServiceBus()` | `AddAzureServiceBusTransport()` | `IAzureServiceBusTransportBuilder` |
| Google Pub/Sub | `UseGooglePubSub()` | `AddGooglePubSubTransport()` | `IGooglePubSubTransportBuilder` |
| AWS SQS | `UseAwsSqs()` | `AddAwsSqsTransport()` | `IAwsSqsTransportBuilder` |

Each `Use*` has two overloads — `(configure)` and `(name, configure)` — where `name` keys the
transport for multi-transport hosts.

## Common Pattern

All transports follow the same DI registration pattern — a per-transport `Use*` extension taking an
optional name and a fluent builder. There is no generic `AddTransport<TOptions>`:
```csharp
services.AddDispatch(dispatch =>
{
    dispatch.UseRabbitMQ("rabbitmq", rmq => rmq.ConnectionString("amqps://..."));
});
```

Each transport registers: `ITransportSender`, `ITransportReceiver`, `ITransportSubscriber` (keyed by name), plus telemetry decorators, health checks, and `IValidateOptions<T>` validators.
