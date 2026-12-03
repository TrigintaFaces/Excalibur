using Excalibur.Dispatch;
using Excalibur.EventSourcing;

namespace Company.ExcaliburCqrs.Application.Commands;

/// <summary>Ships an existing order and returns its committed write receipt.</summary>
public sealed record ShipOrderCommand(Guid OrderId) : IDispatchAction<SaveResult>;
