namespace Company.DispatchWorker.Workers;

/// <summary>
/// Scaffolding for work this service runs on a timer, such as a reconciliation sweep or a cache refresh.
/// </summary>
/// <remarks>
/// This is <b>not</b> how received messages reach your handlers. Broker messages are delivered by the
/// inbound pump registered in <c>Program.cs</c>, which runs them through the dispatch pipeline; a handler
/// needs nothing from this class. Delete it if the service has no periodic work of its own.
/// </remarks>
public sealed class OrderProcessingWorker : BackgroundService
{
    private readonly ILogger<OrderProcessingWorker> _logger;

    public OrderProcessingWorker(ILogger<OrderProcessingWorker> logger)
    {
        _logger = logger;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("Order processing worker started");

        while (!stoppingToken.IsCancellationRequested)
        {
            _logger.LogDebug("Worker running at: {Time}", DateTimeOffset.UtcNow);
            await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken).ConfigureAwait(false);
        }

        _logger.LogInformation("Order processing worker stopping");
    }
}
