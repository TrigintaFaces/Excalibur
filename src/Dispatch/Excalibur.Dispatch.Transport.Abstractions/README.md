# Excalibur.Dispatch.Transport.Abstractions

Abstractions for message transport implementations in the Excalibur framework.

## Installation

```bash
dotnet add package Excalibur.Dispatch.Transport.Abstractions
```

## Key Types

- `ITransportSender` - Sends a `TransportMessage` or a batch to a destination
- `ITransportReceiver` - Pulls `TransportReceivedMessage` batches and settles them (`AcknowledgeAsync`, `RejectAsync`)
- `ITransportSubscriber` - Push-based subscription; the handler returns a `MessageAction` (`Acknowledge`, `Reject`, `Requeue`)
- `TransportMessage` / `TransportReceivedMessage` - The transport-neutral outbound and inbound message shapes
- `DelegatingTransportSender` / `DelegatingTransportReceiver` / `DelegatingTransportSubscriber` - Base classes for decorators
- `TransportSettlementException` - Raised when settlement fails or its outcome is unknown
- `CloudEventBinding` - The CloudEvents attribute spelling a transport speaks; `WithCloudEvent` / `TryGetCloudEvent` attach and read an event

## Usage

This package is used when implementing custom transport providers or when you need transport-agnostic code.
`RejectAsync(requeue: false)` is the dead-letter outcome: a configured dead-letter destination receives the
message, and without one it is discarded with a warning. See `src/Dispatch/Excalibur.Dispatch.Transport.Abstractions/ARCHITECTURE.md` in the source repository for the
settlement, dead-letter and CloudEvents guarantees.

## Available Transports

- `Excalibur.Dispatch.Transport.RabbitMQ` - RabbitMQ transport
- `Excalibur.Dispatch.Transport.Kafka` - Apache Kafka transport
- `Excalibur.Dispatch.Transport.AzureServiceBus` - Azure Service Bus transport
- `Excalibur.Dispatch.Transport.AwsSqs` - AWS SQS transport
- `Excalibur.Dispatch.Transport.GooglePubSub` - Google Cloud Pub/Sub transport

## License

This project is multi-licensed under:
- [Excalibur License 1.1](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-EXCALIBUR.txt)
- [AGPL-3.0-or-later](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-AGPL-3.0.txt)
- [SSPL-1.0](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-SSPL-1.0.txt)

See [LICENSE](https://github.com/TrigintaFaces/Excalibur/blob/main/LICENSE) for details.
