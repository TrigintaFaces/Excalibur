// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics;
using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace Excalibur.Integration.Tests.Data.EventStore;

[Collection(SqlServerBoundedReaderCollection.Name)]
[Trait("Category", "Integration")]
[Trait("Component", "EventStore")]
[Trait("Pattern", "Contract")]
[Trait("Database", "SqlServer")]
public sealed class MultiTenantSampleShould(SqlServerEventStoreContainerFixture fixture)
{
    [Fact]
    public async Task PersistAndAuditActualHttpCommandsWithoutCollapsingTenantIdentity()
    {
        fixture.DockerAvailable.ShouldBeTrue("The real sample requires SQL Server; never skip.");
        await using var eu = await SqlServerIdentityTestDatabase.CreateAsync(fixture.ConnectionString);
        await using var us = await SqlServerIdentityTestDatabase.CreateAsync(fixture.ConnectionString);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var sample = SampleDirectory();

        // The sample builds under the same configuration as this test assembly, so the directory
        // name is a property of this build. Read it from the assembly rather than branching on a
        // compile-time symbol: a conditional here compiles the file to two different syntaxes, and
        // only one of them is ever evaluated, so neither can be certified. Asserted rather than
        // defaulted -- guessing a configuration would look for the sample in a directory that does
        // not exist and report it as a missing build.
        var configuration = typeof(MultiTenantSampleShould).Assembly
            .GetCustomAttribute<AssemblyConfigurationAttribute>()?.Configuration
            ?? throw new InvalidOperationException(
                "The test assembly must carry AssemblyConfigurationAttribute to locate the sample build.");
        var assembly = Path.Combine(sample, "bin", configuration, "net10.0", "MultiTenantEventSourcing.dll");
        File.Exists(assembly).ShouldBeTrue("The project reference must build the actual sample.");
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = sample, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        start.ArgumentList.Add(assembly);
        start.ArgumentList.Add("--urls");
        start.ArgumentList.Add("http://127.0.0.1:0");
        start.Environment["ConnectionStrings__TenantEu"] = eu.ConnectionString;
        start.Environment["ConnectionStrings__TenantUs"] = us.ConnectionString;
        start.Environment["ASPNETCORE_ENVIRONMENT"] = "Development";
        var listening = new TaskCompletionSource<Uri>(TaskCreationOptions.RunContinuationsAsynchronously);
        var output = new ConcurrentQueue<string>();
        using var process = new Process { StartInfo = start, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, args) =>
        {
            if (args.Data is not null) { output.Enqueue(args.Data); }
            const string marker = "Now listening on: ";
            var index = args.Data?.IndexOf(marker, StringComparison.Ordinal) ?? -1;
            if (index >= 0 && Uri.TryCreate(args.Data![(index + marker.Length)..], UriKind.Absolute, out var address))
            {
                listening.TrySetResult(address);
            }
        };
        process.Exited += (_, _) => listening.TrySetException(new InvalidOperationException("Sample exited before accepting HTTP requests."));
        process.Start().ShouldBeTrue();
        process.BeginOutputReadLine();
        var errorOutput = process.StandardError.ReadToEndAsync();
        try
        {
            using var client = new HttpClient { BaseAddress = await listening.Task.WaitAsync(deadline.Token) };
            using var shards = await ReadJsonAsync(client, "/shards", deadline.Token);
            shards.RootElement.GetProperty("registeredShards").GetArrayLength().ShouldBe(2);
            var destinations = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["tenant-acme"] = "shard-us-1", ["tenant-contoso"] = "shard-eu-1",
                ["tenant-globex"] = "shard-us-1", ["Tenant-acme"] = "shard-eu-1",
            };
            var expectedEu = new Dictionary<string, string>(StringComparer.Ordinal);
            var expectedUs = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (tenant, shard) in destinations)
            {
                using var mapping = await ReadJsonAsync(client, "/shards/" + Uri.EscapeDataString(tenant), deadline.Token);
                mapping.RootElement.GetProperty("shardId").GetString().ShouldBe(shard);
                using var request = OrderRequest(tenant);
                using var response = await client.SendAsync(request, deadline.Token);
                response.StatusCode.ShouldBe(HttpStatusCode.Created);
                using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(deadline.Token));
                var id = body.RootElement.GetProperty("orderId").GetGuid().ToString();
                (shard == "shard-eu-1" ? expectedEu : expectedUs).Add(id, tenant);
            }
            // URI identity is preserved; this deliberately does not use an HTTP header whose
            // optional whitespace may be normalized by the transport before reaching the sample.
            using var padded = await ReadJsonAsync(client, "/shards/tenant-acme%20", deadline.Token);
            padded.RootElement.GetProperty("tenantId").GetString().ShouldBe("tenant-acme ");
            padded.RootElement.GetProperty("shardId").GetString().ShouldBe("shard-eu-1");
            foreach (var tenant in new[] { "unknown", "TENANT-ACME" })
            {
                using var mapping = await client.GetAsync(new Uri("/shards/" + tenant, UriKind.Relative), deadline.Token);
                mapping.StatusCode.ShouldBe(HttpStatusCode.NotFound);
                using var request = OrderRequest(tenant);
                using var response = await client.SendAsync(request, deadline.Token);
                response.IsSuccessStatusCode.ShouldBeFalse();
            }
            using (var request = OrderRequest(null))
            using (var response = await client.SendAsync(request, deadline.Token))
            {
                response.IsSuccessStatusCode.ShouldBeFalse();
            }
            await VerifyRowsAsync(eu.ConnectionString, expectedEu, deadline.Token);
            await VerifyRowsAsync(us.ConnectionString, expectedUs, deadline.Token);
            using var audit = await ReadJsonAsync(client, "/audit/recent?take=30", deadline.Token);
            var successful = audit.RootElement.EnumerateArray().Where(row => row.GetProperty("statusCode").GetInt32() == 200).ToArray();
            successful.Length.ShouldBe(4);
            foreach (var tenant in destinations.Keys)
            {
                successful.Count(row => row.GetProperty("tenantId").GetString() == tenant).ShouldBe(1);
            }
        }
        catch (Exception error)
        {
            if (!process.HasExited) { process.Kill(entireProcessTree: true); }
            await process.WaitForExitAsync(CancellationToken.None);
            throw new InvalidOperationException("Actual sample failed. stdout:\n" + string.Join('\n', output)
                + "\nstderr:\n" + await errorOutput, error);
        }
        finally
        {
            if (!process.HasExited) { process.Kill(entireProcessTree: true); }
            await process.WaitForExitAsync(CancellationToken.None);
            _ = await errorOutput;
        }
    }

    private static HttpRequestMessage OrderRequest(string? tenant)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/orders")
        {
            Content = new StringContent("{\"total\":125.50}", Encoding.UTF8, "application/json"),
        };
        if (tenant is not null) { request.Headers.Add("X-Tenant-Id", tenant); }
        return request;
    }

    private static async Task<JsonDocument> ReadJsonAsync(HttpClient client, string path, CancellationToken token)
    {
        using var response = await client.GetAsync(new Uri(path, UriKind.Relative), token);
        response.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
    }

    private static async Task VerifyRowsAsync(string connectionString, Dictionary<string, string> expected, CancellationToken token)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(token);
        await using var command = new SqlCommand("SELECT AggregateId, TenantId FROM dbo.EventStoreEvents", connection);
        await using var rows = await command.ExecuteReaderAsync(token);
        var actual = new Dictionary<string, string>(StringComparer.Ordinal);
        while (await rows.ReadAsync(token)) { actual.Add(rows.GetString(0), rows.GetString(1)); }
        actual.Count.ShouldBe(expected.Count);
        foreach (var (id, tenant) in expected) { actual[id].ShouldBe(tenant); }
    }

    private static string SampleDirectory()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var sample = Path.Combine(directory.FullName, "samples", "11-real-world", "MultiTenantEventSourcing");
            if (File.Exists(Path.Combine(sample, "MultiTenantEventSourcing.csproj"))) { return sample; }
        }
        throw new DirectoryNotFoundException("Cannot locate the actual multi-tenant sample project.");
    }
}
