// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

// ============================================================================
// Cosmos DB Event Store Sample
// ============================================================================
// This sample demonstrates event sourcing with Azure Cosmos DB:
// - CosmosDbEventStore configuration
// - Partition key strategies
// - Event stream append and read operations
// - Aggregate rehydration from events
// - Local development with Cosmos DB Emulator
//
// Partition Strategy:
// Events are partitioned by stream ID (t:tenantId:aggregateType:aggregateId) for optimal
// per-aggregate operations. This provides:
// - Atomic expected-version admission within an aggregate
// - Efficient queries for aggregate events
// - Transactional writes for up to 99 events plus the stream head
// Use a fresh protocol container and one reported writable region. Ordinary reads
// retain the account's consistency model; partitioning alone does not make them strong.
// ============================================================================

#pragma warning disable CA1506 // Avoid excessive class coupling - expected for sample demonstrating multiple integrations

using CosmosDbEventStoreSample.Domain.Aggregates;

using Excalibur.Dispatch;
using Excalibur.EventSourcing;
using Excalibur.EventSourcing.CosmosDb;

using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CosmosDbEventStoreSample;

/// <summary>Runs the console sample's real persistence flow with consumer DI registration.</summary>
public static class CosmosDbSample
{
    /// <summary>Executes the sample. Each supplied client is owned by its service provider.</summary>
    /// <param name="args">Console arguments.</param>
    /// <param name="configurationOverride">Optional configuration for an isolated execution.</param>
    /// <param name="clientFactory">Optional factory creating a new owned client for each provider.</param>
    public static async Task RunAsync(string[] args, IConfiguration? configurationOverride = null, Func<CosmosClient>? clientFactory = null)
    {
        Console.WriteLine("=================================================");
        Console.WriteLine("  Cosmos DB Event Store Sample");
        Console.WriteLine("=================================================");
        Console.WriteLine();

        if (args is ["--illustrative"])
        {
        	Console.WriteLine("Illustrative mode: no database operations are performed.");
        	RunDemoMode();
        	return;
        }

        if (args.Length > 0 && args is not ["--real"])
        {
        	throw new ArgumentException("Usage: dotnet run -- [--real|--illustrative]");
        }

        using var operationDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var operationToken = operationDeadline.Token;

        // Load configuration
        var configuration = configurationOverride ?? new ConfigurationBuilder()
        	.SetBasePath(Directory.GetCurrentDirectory())
        	.AddJsonFile("appsettings.json", optional: true)
        	.AddEnvironmentVariables()
        	.Build();

        // Check for emulator connection string
        var connectionString = configuration["CosmosDb:ConnectionString"];
        if (string.IsNullOrWhiteSpace(connectionString))
        {
        	throw new InvalidOperationException("Real mode requires CosmosDb:ConnectionString (or CosmosDb__ConnectionString), including for the emulator. Use --illustrative for an offline example.");
        }

        var useEmulator = connectionString.Contains("localhost:8081", StringComparison.OrdinalIgnoreCase);
        var databaseName = configuration["CosmosDb:DatabaseName"] ?? "events";
        var containerName = configuration["CosmosDb:ContainerName"] ?? "events";

        if (useEmulator)
        {
        	Console.WriteLine("Configuration: Using Cosmos DB Emulator");
        	Console.WriteLine();
        	Console.WriteLine("  To install the emulator:");
        	Console.WriteLine("    winget install Microsoft.Azure.CosmosEmulator");
        	Console.WriteLine();

        }
        else
        {
        	Console.WriteLine("Configuration: Using Azure Cosmos DB");
        }

        Console.WriteLine();

        // Configure services
        var services = new ServiceCollection();

        // Add logging
        services.AddLogging(builder =>
        	builder.AddConsole().SetMinimumLevel(LogLevel.Warning));

        // Register event types so the serializer resolves them without an assembly scan.
        services.AddEventTypesFromAssembly(typeof(CosmosDbSample).Assembly);

        // Add Cosmos DB client
        // Note: In production, use CosmosClientOptions for connection pooling, retry policies, etc.
        services.AddSingleton(_ =>
        {
        	var cosmosClientOptions = new CosmosClientOptions
        	{
        		// Enable diagnostics for debugging
        		CosmosClientTelemetryOptions = new CosmosClientTelemetryOptions { DisableDistributedTracing = false },
        		// Connection mode: Direct is faster for Azure, Gateway works with emulator
        		ConnectionMode = useEmulator ? ConnectionMode.Gateway : ConnectionMode.Direct,
        		// Serialize enums as strings for readability
        		SerializerOptions = new CosmosSerializationOptions { PropertyNamingPolicy = CosmosPropertyNamingPolicy.CamelCase }
        	};

        	return clientFactory?.Invoke() ?? new CosmosClient(connectionString, cosmosClientOptions);
        });

        // Add Excalibur event sourcing with Cosmos DB event store
        services.AddExcalibur(excalibur => excalibur.AddEventSourcing(builder =>
        {
        	// Configure Cosmos DB via the fluent builder.
        	// The CosmosClient is already registered above; the builder uses Client() for that path
        	// or we can configure store-specific options via post-configure.
        	_ = builder.UseCosmosDb(cosmos =>
        	{
        		// The CosmosClient is already registered in DI above, so no connection config needed.
        		// The store resolves CosmosClient from DI automatically.
        		cosmos.ContainerName(containerName);
        	});

        	_ = builder.AddRepository<BankAccountAggregate, Guid>(id => new BankAccountAggregate(id));
        }));

        // Advanced event store options
        services.Configure<Excalibur.EventSourcing.CosmosDb.CosmosDbEventStoreOptions>(options =>
        {
        	options.PartitionKeyPath = "/streamId";
        	options.DatabaseName = databaseName;
        	options.CreateContainerIfNotExists = true;
        	options.ContainerThroughput = 400; // Minimum for development
        	options.MaxBatchSize = 100; // Change-feed page hint; atomic appends are limited to 99 events.
        	options.ChangeFeedPollIntervalMs = 1000;
        });

        await using var provider = services.BuildServiceProvider();

        try
        {
        	// Ensure database exists
        	Console.WriteLine("Initializing Cosmos DB...");
        	var cosmosClient = provider.GetRequiredService<CosmosClient>();

        	var databaseResponse = await cosmosClient.CreateDatabaseIfNotExistsAsync(databaseName, cancellationToken: operationToken);
        	Console.WriteLine($"  Database: {databaseResponse.Database.Id}");

        	Console.WriteLine("  Cosmos DB initialized successfully!");
        	Console.WriteLine();
        }
        catch (Exception ex)
        {
        	Console.WriteLine($"  Failed to connect to Cosmos DB: {ex.Message}");
        	Console.WriteLine();
        	Console.WriteLine("  Make sure the Cosmos DB Emulator is running or");
        	Console.WriteLine("  configure a valid connection string in appsettings.json");
        	Console.WriteLine();
        	throw;
        }

        // Get the repository
        var repository = provider.GetRequiredService<IEventSourcedRepository<BankAccountAggregate, Guid>>();

        // Demonstrate event sourcing with Cosmos DB
        await DemonstrateBankAccountOperationsAsync(repository, services, operationToken);

        Console.WriteLine();
        Console.WriteLine("=================================================");
        Console.WriteLine("  Sample Complete!");
        Console.WriteLine("=================================================");
        Console.WriteLine();
        Console.WriteLine("Key patterns demonstrated:");
        Console.WriteLine("  - Cosmos DB event store configuration");
        Console.WriteLine("  - Partition key strategy (by stream ID)");
        Console.WriteLine("  - Event stream append with transactional batch");
        Console.WriteLine("  - Aggregate rehydration from events");
        Console.WriteLine("  - Business invariant enforcement");
        Console.WriteLine();
        Console.WriteLine("Partition Key Strategy:");
        Console.WriteLine("  - Events are partitioned by streamId (t:tenantId:aggregateType:aggregateId)");
        Console.WriteLine("  - The leading tenant segment gives each tenant its own partition and version sequence");
        Console.WriteLine("  - Atomic appends enforce expected versions; reads use the account consistency model");
        Console.WriteLine("  - Optimal for loading/saving individual aggregates");
        Console.WriteLine();

        static async Task DemonstrateBankAccountOperationsAsync(
        	IEventSourcedRepository<BankAccountAggregate, Guid> repository, IServiceCollection services, CancellationToken cancellationToken)
        {
        	Console.WriteLine("Step 1: Opening a new bank account");
        	Console.WriteLine("  This creates a BankAccountAggregate and raises AccountOpened event.");
        	Console.WriteLine();

        	var accountId = Guid.NewGuid();
        	var account = BankAccountAggregate.Open(
        		accountId,
        		"Jane Doe",
        		"Savings",
        		initialDeposit: 1000m);

        	// Save the aggregate to Cosmos DB
        	VerifySave(await repository.SaveAsync(account, cancellationToken), account);

        	Console.WriteLine($"  Account ID: {accountId}");
        	Console.WriteLine($"  Account Holder: {account.AccountHolder}");
        	Console.WriteLine($"  Account Type: {account.AccountType}");
        	Console.WriteLine($"  Initial Balance: {account.Balance:C}");
        	Console.WriteLine($"  Status: {account.Status}");
        	Console.WriteLine();

        	Console.WriteLine("Step 2: Making deposits");
        	Console.WriteLine("  Each deposit raises a MoneyDeposited event.");
        	Console.WriteLine();

        	// Reload the aggregate from Cosmos DB
        	var loadedAccount = await repository.GetByIdAsync(accountId, cancellationToken);
        	if (loadedAccount == null)
        	{
        		throw new InvalidOperationException("Failed to reload the persisted account.");
        	}

        	loadedAccount.Deposit(500m, "Paycheck - January");
        	loadedAccount.Deposit(250m, "Bonus");

        	VerifySave(await repository.SaveAsync(loadedAccount, cancellationToken), loadedAccount);

        	Console.WriteLine($"  Deposited: $500.00 (Paycheck - January)");
        	Console.WriteLine($"  Deposited: $250.00 (Bonus)");
        	Console.WriteLine($"  New Balance: {loadedAccount.Balance:C}");
        	Console.WriteLine($"  Transaction Count: {loadedAccount.TransactionCount}");
        	Console.WriteLine();

        	Console.WriteLine("Step 3: Making withdrawals");
        	Console.WriteLine("  Withdrawals enforce the no-negative-balance invariant.");
        	Console.WriteLine();

        	loadedAccount = await repository.GetByIdAsync(accountId, cancellationToken);
        	if (loadedAccount == null)
        	{
        		throw new InvalidOperationException("Failed to reload the persisted account.");
        	}

        	loadedAccount.Withdraw(200m, "ATM Withdrawal");
        	loadedAccount.Withdraw(50m, "Coffee Shop");

        	VerifySave(await repository.SaveAsync(loadedAccount, cancellationToken), loadedAccount);

        	Console.WriteLine($"  Withdrew: $200.00 (ATM Withdrawal)");
        	Console.WriteLine($"  Withdrew: $50.00 (Coffee Shop)");
        	Console.WriteLine($"  New Balance: {loadedAccount.Balance:C}");
        	Console.WriteLine($"  Transaction Count: {loadedAccount.TransactionCount}");
        	Console.WriteLine();

        	Console.WriteLine("Step 4: Attempting overdraft (should fail)");
        	Console.WriteLine("  Business rule: Cannot withdraw more than available balance.");
        	Console.WriteLine();

        	loadedAccount = await repository.GetByIdAsync(accountId, cancellationToken);
        	if (loadedAccount == null)
        	{
        		throw new InvalidOperationException("Failed to reload the persisted account.");
        	}

        	var overdraftRejected = false;
        	try
        	{
        		loadedAccount.Withdraw(10000m, "Attempted Overdraft");
        	}
        	catch (InvalidOperationException ex)
        	{
        		overdraftRejected = true;
        		Console.WriteLine($"  Correctly rejected: {ex.Message}");
        	}
        	if (!overdraftRejected)
        	{
        		throw new InvalidOperationException("Overdraft should have been rejected.");
        	}

        	Console.WriteLine();

        	Console.WriteLine("Step 5: Rehydrating aggregate from event store");
        	Console.WriteLine("  Loading the aggregate replays all events to rebuild state.");
        	Console.WriteLine();

        	await using var verificationProvider = services.BuildServiceProvider();
        	var verificationRepository = verificationProvider.GetRequiredService<IEventSourcedRepository<BankAccountAggregate, Guid>>();
        	var rehydratedAccount = await verificationRepository.GetByIdAsync(accountId, cancellationToken);
        	if (rehydratedAccount == null)
        	{
        		throw new InvalidOperationException("Failed to reload the persisted account.");
        	}

        	Console.WriteLine($"  Account ID: {rehydratedAccount.Id}");
        	Console.WriteLine($"  Account Holder: {rehydratedAccount.AccountHolder}");
        	Console.WriteLine($"  Current Balance: {rehydratedAccount.Balance:C}");
        	Console.WriteLine($"  Status: {rehydratedAccount.Status}");
        	Console.WriteLine($"  Transaction Count: {rehydratedAccount.TransactionCount}");
        	Console.WriteLine($"  Opened At: {rehydratedAccount.OpenedAt:u}");
        	Console.WriteLine($"  Aggregate Version: {rehydratedAccount.Version}");
        	if (rehydratedAccount.Id != accountId || rehydratedAccount.AccountHolder != "Jane Doe" ||
        		rehydratedAccount.AccountType != "Savings" || rehydratedAccount.Balance != 1500m ||
        		rehydratedAccount.Status != AccountStatus.Active || rehydratedAccount.TransactionCount != 5 ||
        		rehydratedAccount.Version != 5)
        	{
        		throw new InvalidOperationException("Persisted account state did not match the saved event stream.");
        	}
        	Console.WriteLine();
        }

        static void RunDemoMode()
        {
        	Console.WriteLine("=== Demo Mode Output ===");
        	Console.WriteLine();
        	Console.WriteLine("Step 1: Opening a new bank account");
        	Console.WriteLine("  Account ID: 12345678-1234-1234-1234-123456789abc");
        	Console.WriteLine("  Account Holder: Jane Doe");
        	Console.WriteLine("  Account Type: Savings");
        	Console.WriteLine("  Initial Balance: $1,000.00");
        	Console.WriteLine("  Status: Active");
        	Console.WriteLine();
        	Console.WriteLine("Step 2: Making deposits");
        	Console.WriteLine("  Deposited: $500.00 (Paycheck - January)");
        	Console.WriteLine("  Deposited: $250.00 (Bonus)");
        	Console.WriteLine("  New Balance: $1,750.00");
        	Console.WriteLine("  Transaction Count: 3");
        	Console.WriteLine();
        	Console.WriteLine("Step 3: Making withdrawals");
        	Console.WriteLine("  Withdrew: $200.00 (ATM Withdrawal)");
        	Console.WriteLine("  Withdrew: $50.00 (Coffee Shop)");
        	Console.WriteLine("  New Balance: $1,500.00");
        	Console.WriteLine("  Transaction Count: 5");
        	Console.WriteLine();
        	Console.WriteLine("Step 4: Attempting overdraft");
        	Console.WriteLine("  Correctly rejected: Insufficient funds.");
        	Console.WriteLine();
        	Console.WriteLine("Step 5: Rehydrating aggregate");
        	Console.WriteLine("  Aggregate Version: 5");
        	Console.WriteLine();
        	Console.WriteLine("=================================================");
        	Console.WriteLine("  Demo Complete!");
        	Console.WriteLine("=================================================");
        }
    }

    private static void VerifySave(SaveResult result, BankAccountAggregate account)
    {
        if (result.CommittedVersion != account.Version)
        {
            throw new InvalidOperationException("The save receipt did not match the aggregate's committed version.");
        }
    }
}
