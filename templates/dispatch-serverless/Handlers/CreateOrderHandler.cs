using Company.DispatchServerless.Messages;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery;

using Microsoft.Extensions.Logging;

namespace Company.DispatchServerless.Handlers;

/// <summary>
/// Handler for <see cref="CreateOrderAction"/>.
/// </summary>
public sealed class CreateOrderHandler : IActionHandler<CreateOrderAction>
{
    private readonly ILogger<CreateOrderHandler> _logger;

    public CreateOrderHandler(ILogger<CreateOrderHandler> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public ValueTask HandleAsync(CreateOrderAction action, IMessageContext context, CancellationToken cancellationToken)
    {
        _logger.LogInformation(
            "Creating order {OrderId} for customer {CustomerId}, amount {Amount}",
            action.OrderId,
            action.CustomerId,
            action.TotalAmount);

        // TODO: Add your order creation logic here.
        // For example: save to database, publish integration events, etc.

        return ValueTask.CompletedTask;
    }
}
