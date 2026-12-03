using Excalibur.Dispatch.Configuration;
using Excalibur.Dispatch.Observability.Metrics;
using Excalibur.Saga.Orchestration;
using Company.ExcaliburSaga.Messages;
using Company.ExcaliburSaga.Sagas;
#if (UseSqlServer)
#elif (UsePostgreSql)
#endif
var builder = WebApplication.CreateBuilder(args);

builder.Services.AddControllers();
builder.Services.AddEndpointsApiExplorer();

builder.Services.AddDispatch(dispatch =>
{
    // Sagas are registered by AddExcalibur below, not as handlers. When you add an action or event
    // handler, register it with dispatch.AddDiscoveredHandlers(): the source generator emits that method
    // once the project contains a handler, and it is the registration that survives trimming.
#if (UseKafka)
    dispatch.UseKafka(kafka =>
    {
        kafka.BootstrapServers(builder.Configuration["Kafka:BootstrapServers"] ?? "localhost:9092");
    });
#elif (UseRabbitMQ)
    dispatch.UseRabbitMQ(rmq =>
    {
        rmq.ConnectionString(builder.Configuration["RabbitMQ:ConnectionString"]
            ?? throw new InvalidOperationException("RabbitMQ:ConnectionString is required."));
    });
#elif (UseAzureServiceBus)
    dispatch.UseAzureServiceBus(asb =>
    {
        asb.ConnectionString(builder.Configuration["AzureServiceBus:ConnectionString"]
            ?? throw new InvalidOperationException("AzureServiceBus:ConnectionString is required."));
        asb.ConfigureOptions(options => options.Sender.DefaultEntityName = builder.Configuration["AzureServiceBus:EntityName"] ?? "orders");
    });
#elif (UseAwsSqs)
    dispatch.UseAwsSqs(sqs =>
    {
        sqs.UseRegion(builder.Configuration["AWS:Region"] ?? "us-east-1");
    });
#elif (UseGooglePubSub)
    dispatch.UseGooglePubSub(pubsub =>
    {
        pubsub.ProjectId(builder.Configuration["GooglePubSub:ProjectId"] ?? "my-project");
    });
#endif
});

// This remains ordinary save-then-dispatch. For the explicit primary SQL atomic profile,
// see PRIMARY-SQL-ATOMIC.md; selecting a SQL saga store alone does not enable it.
builder.Services.AddExcalibur(excalibur => excalibur
    .AddSagas(saga =>
    {
#if (UseSqlServer)
        saga.UseSqlServer(sql => sql.ConnectionStringName("SagaStore"));
#elif (UsePostgreSql)
        saga.UsePostgres(pg => pg.ConnectionStringName("SagaStore"));
#elif (UseInMemoryDatabase)
        saga.WithInMemoryStore();
#endif
        saga.WithCoordination()
#if (UsePostgreSql)
            // The PostgreSQL saga provider stores saga state only; there is no durable PostgreSQL
            // timeout store. Timeouts are therefore kept in process memory and every pending timeout
            // is LOST ON RESTART while the saga state waiting for it survives. Startup refuses that
            // pairing unless it is accepted here. Remove this opt-out once a durable timeout store is
            // registered ahead of WithTimeouts().
            .WithTimeouts(timeouts => timeouts.AllowVolatileTimeoutStore = true)
#else
            // In-memory timeout storage is a single-process demonstration and is lost on restart.
            // A durable timeout store registered by the selected provider BEFORE this call takes
            // precedence; the in-memory store is only added when none is registered yet.
            .WithTimeouts()
#endif
            .WithInstrumentation();
    }));

builder.Services.AddSaga<OrderSaga, OrderSagaState>();
SagaRegistry.Register<OrderSaga, OrderSagaState>(saga => saga
    .StartsWith<StartOrderProcessing>()
    .Handles<PaymentCollected>()
    .Handles<InventoryReserved>()
    .Handles<OrderShipped>()
    .Handles<PaymentTimedOut>());

// OpenTelemetry: one call registers all Dispatch meters + activity sources
builder.Services.AddOpenTelemetry()
    .AddDispatchInstrumentation();

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    app.UseDeveloperExceptionPage();
}

app.UseHttpsRedirection();
app.UseAuthorization();
app.MapControllers();

app.Run();
