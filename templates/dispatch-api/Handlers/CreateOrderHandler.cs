using Company.DispatchApi.Actions;
using Company.DispatchApi.Infrastructure;
using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery;

namespace Company.DispatchApi.Handlers;

/// <summary>
/// Handles <see cref="CreateOrderAction"/> requests.
/// </summary>
public sealed class CreateOrderHandler : IActionHandler<CreateOrderAction, Guid>
{
    private readonly InMemoryOrderStore _orderStore;
    private readonly ILogger<CreateOrderHandler> _logger;

    public CreateOrderHandler(InMemoryOrderStore orderStore, ILogger<CreateOrderHandler> logger)
    {
        _orderStore = orderStore;
        _logger = logger;
    }

    /// <inheritdoc />
    public ValueTask<Guid> HandleAsync(CreateOrderAction action, IMessageContext context, CancellationToken cancellationToken)
    {
        var orderId = Guid.NewGuid();

        _orderStore.Save(orderId, action.ProductId, action.Quantity, "Created");

        _logger.LogInformation("Order {OrderId} created for product {ProductId}, quantity {Quantity}",
            orderId, action.ProductId, action.Quantity);

        return ValueTask.FromResult(orderId);
    }
}
