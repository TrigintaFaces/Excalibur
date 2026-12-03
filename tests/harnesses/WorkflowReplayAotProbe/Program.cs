using System.Text.Json.Serialization;
using Excalibur.Dispatch;
using Excalibur.EventSourcing;
using Excalibur.EventSourcing.InMemory;
#if WORKFLOW_SQLSERVER || WORKFLOW_SQLITE
using Excalibur.EventSourcing.DependencyInjection;
#endif
#if WORKFLOW_SQLSERVER
using Excalibur.EventSourcing.SqlServer;
#endif
#if WORKFLOW_SQLITE
using Microsoft.Data.Sqlite;
#endif
using Excalibur.Workflows;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

var services = new ServiceCollection();
#if WORKFLOW_SQLSERVER
    var connection = Environment.GetEnvironmentVariable("WORKFLOW_SQL")
        ?? throw new InvalidOperationException("Set WORKFLOW_SQL for the SqlServer profile.");
    services.AddLogging();
    services.AddExcalibur(x => x.AddEventSourcing(es => es.UseSqlServer(sql =>
        sql.ConnectionString(connection).EventTypeInfoResolver(ProbeJsonContext.Default))));
#elif WORKFLOW_SQLITE
    var databasePath = Environment.GetEnvironmentVariable("WORKFLOW_SQLITE")
        ?? throw new InvalidOperationException("Set WORKFLOW_SQLITE to an isolated database file for the Sqlite profile.");
    var connection = new SqliteConnectionStringBuilder { DataSource = databasePath, Pooling = false }.ToString();
    await using (var database = new SqliteConnection(connection))
    {
        await database.OpenAsync();
        await using var command = database.CreateCommand();
#pragma warning disable CA2100 // The probe copies the shipping provider schema, not user-supplied SQL.
        command.CommandText = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "sqlite-schema.sql"));
#pragma warning restore CA2100
        await command.ExecuteNonQueryAsync();
    }
    services.AddLogging();
    services.AddExcalibur(x => x.AddEventSourcing(es => es.UseSqlite(options =>
    {
        options.ConnectionString = connection;
        options.EventTypeInfoResolver = ProbeJsonContext.Default;
    })));
#else
    services.AddInMemoryEventStore();
    services.AddSingleton<IEventStore>(sp => sp.GetRequiredKeyedService<IEventStore>("inmemory"));
#endif
services.AddSingleton<IEventSerializer>(new AotJsonEventSerializer(ProbeJsonContext.Default,
    typeof(WorkflowStarted), typeof(WorkflowCompleted)));
services.AddWorkflows(ProbeJsonContext.Default);
services.Configure<WorkflowOptions>(options => options.MaxReplayEvents = 2);
var executions = 0;
services.AddWorkflow<string, object?>("bounded", (_, input, _) =>
{
    executions++;
    return ValueTask.FromResult<object?>(input);
});
await using var provider = services.BuildServiceProvider();
var executor = provider.GetRequiredService<IWorkflowExecutor>();
var instanceId = $"native-{Guid.NewGuid():N}";
await executor.StartAsync("bounded", instanceId, "payload", CancellationToken.None);
await executor.StartAsync("bounded", instanceId, "payload", CancellationToken.None);
if (executions != 1 || await executor.GetStatusAsync(instanceId, CancellationToken.None) != WorkflowStatus.Completed)
{
    throw new InvalidOperationException("Exact-limit replay did not preserve completed execution.");
}

provider.GetRequiredService<IOptions<WorkflowOptions>>().Value.MaxReplayEvents = 1;
var oversized = await executor.GetStateAsync(instanceId, CancellationToken.None);
if (oversized?.FailureReason is not { } reason || !reason.Contains("MaxReplayEvents", StringComparison.Ordinal))
{
    throw new InvalidOperationException("Oversized journal was accepted.");
}

if (executions != 1) { throw new InvalidOperationException("Rejected replay executed workflow code."); }
Console.WriteLine("PASS: exact-limit replay and oversized-journal rejection.");

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(WorkflowStarted))]
[JsonSerializable(typeof(WorkflowCompleted))]
[JsonSerializable(typeof(string))]
internal sealed partial class ProbeJsonContext : JsonSerializerContext;
