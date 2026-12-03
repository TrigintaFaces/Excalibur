// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

using Excalibur.Data.OpenSearch;
using Excalibur.Data.OpenSearch.MaterializedViews;
using Excalibur.Data.OpenSearch.Persistence;
using Excalibur.Data.OpenSearch.Projections;
using Excalibur.Dispatch;
using Excalibur.EventSourcing;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using OpenSearch.Client;

using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace OpenSearchDocumentAotProbe;

/// <summary>
/// Runs as a published Native AOT executable against a real OpenSearch and records, per document family the
/// OpenSearch package stores, whether the document is stored with its fields and read back.
/// </summary>
/// <remarks>
/// The package declares itself not AOT compatible. This probe measures what a host that ignores that actually
/// gets: a refusal is a safe answer, an empty document reported as stored is not. No framework document type or
/// property is named here; everything is driven through public members and read back over plain HTTP.
/// </remarks>
internal static class Probe
{
	private static int _checks;
	private static int _failures;

#pragma warning disable IL2026, IL3050 // The members under measurement are annotated; calling them is the measurement.
	public static async Task<int> Main(string[] args)
	{
		if (RuntimeFeature.IsDynamicCodeSupported || JsonSerializer.IsReflectionEnabledByDefault)
		{
			Console.WriteLine("FAIL: reflection-based serialization is available; run the published native executable");
			return 2;
		}

		var mode = args.Length > 0 ? args[0] : "all";
		var uri = new Uri(Environment.GetEnvironmentVariable("PROBE_OPENSEARCH") ?? throw new InvalidOperationException("PROBE_OPENSEARCH required"));
		using var http = new HttpClient { BaseAddress = uri };
		var prefix = "aotprobe" + Guid.NewGuid().ToString("N")[..8];

		if (mode is "all" or "deadletter")
		{
			await StepAsync("mode deadletter", () => DeadLetterAsync(uri, http, prefix)).ConfigureAwait(false);
		}

		if (mode is "all" or "views")
		{
			await StepAsync("mode views", () => ViewsAsync(uri, http, prefix)).ConfigureAwait(false);
		}

		if (mode is "all" or "persistence")
		{
			await StepAsync("mode persistence", () => PersistenceAsync(uri, http, prefix)).ConfigureAwait(false);
		}

		if (mode is "all" or "projection")
		{
			await StepAsync("mode projection", () => ProjectionAsync(uri, http, prefix)).ConfigureAwait(false);
		}

		Console.WriteLine(_failures > 0 ? $"FAIL: {_failures} failed, {_checks} passed ({mode})" : $"PASS: {_checks} checks ({mode})");
		return _failures > 0 ? 1 : 0;
	}

	// Built the way a consumer who knows nothing about the framework's documents builds one.
	private static OpenSearchClient Client(Uri uri) => new(new ConnectionSettings(uri));

	private static async Task DeadLetterAsync(Uri uri, HttpClient http, string prefix)
	{
		var handler = new OpenSearchDeadLetterHandler(
			Client(uri),
			Options.Create(new OpenSearchDeadLetterOptions { DeadLetterIndexPrefix = prefix + "-dl" }),
			new ConsoleLog<OpenSearchDeadLetterHandler>());
		await StepAsync("dead letter write", () => handler.HandleDeadLetterAsync(new ProbeOrder { Reference = "o-9", Lines = 4 }, new InvalidOperationException("boom"), CancellationToken.None)).ConfigureAwait(false);
		await RefreshAsync(http).ConfigureAwait(false);
		var stored = await FirstSourceAsync(http, prefix + "-dl-*").ConfigureAwait(false);
		Classify("dead-letter envelope", stored, "originalDocument", "errorMessage", "errorType", "timestamp", "retryCount");
		Soft(
			stored is { } s && s.TryGetProperty("originalDocument", out var original) && original.ValueKind == JsonValueKind.Object && original.TryGetProperty("reference", out var reference) && reference.GetString() == "o-9",
			"dead-letter payload stored with its fields: " + Raw(stored));
		await StepAsync("dead letter retry read", async () =>
			Soft(await handler.RetryDeadLettersAsync($"{prefix}-dl-{DateTimeOffset.UtcNow:yyyy-MM}", 10, CancellationToken.None).ConfigureAwait(false) == 1, "the framework's read finds the dead letter below the retry limit")).ConfigureAwait(false);
	}

	private static async Task ViewsAsync(Uri uri, HttpClient http, string prefix)
	{
		await using var store = new OpenSearchMaterializedViewStore(
			Client(uri),
			Options.Create(new OpenSearchMaterializedViewStoreOptions { NodeUri = uri.ToString(), ViewsIndexName = prefix + "-views", PositionsIndexName = prefix + "-positions", RefreshPolicy = "true" }),
			new ConsoleLog<OpenSearchMaterializedViewStore>(),
			UntenantedContext.Instance,
			new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, TypeInfoResolver = ProbeJson.Default });

		await StepAsync("view save", () => store.SaveAsync("orders", "v-1", new ProbeView("v-1", 2), CancellationToken.None).AsTask()).ConfigureAwait(false);
		await RefreshAsync(http).ConfigureAwait(false);
		var view = await FirstSourceAsync(http, prefix + "-views").ConfigureAwait(false);
		Classify("materialized view document", view, "tenantId", "viewName", "viewId", "data", "createdAt", "updatedAt");
		await StepAsync("view read", async () =>
		{
			var read = await store.GetAsync<ProbeView>("orders", "v-1", CancellationToken.None).ConfigureAwait(false);
			Soft(read is { Id: "v-1", Count: 2 }, "the framework's read returns the view: " + read);
		}).ConfigureAwait(false);

		await StepAsync("position save", async () =>
			Soft(await store.SavePositionAsync("orders", 5, CancellationToken.None).ConfigureAwait(false) == ViewPositionSaveOutcome.Advanced, "position 5 saved")).ConfigureAwait(false);
		await RefreshAsync(http).ConfigureAwait(false);
		var position = await FirstSourceAsync(http, prefix + "-positions").ConfigureAwait(false);
		Classify("materialized view position document", position, "tenantId", "viewName", "position", "createdAt", "updatedAt");
		await StepAsync("position read", async () =>
			Soft(await store.GetPositionAsync("orders", CancellationToken.None).ConfigureAwait(false) == 5, "the framework's read returns position 5")).ConfigureAwait(false);
		await StepAsync("stale position refused", async () =>
			Soft(await store.SavePositionAsync("orders", 3, CancellationToken.None).ConfigureAwait(false) == ViewPositionSaveOutcome.RefusedAsStale, "a lower position is refused as stale")).ConfigureAwait(false);
		await StepAsync("position reset", async () =>
		{
			await store.ResetPositionAsync("orders", CancellationToken.None).ConfigureAwait(false);
			Soft(await store.GetPositionAsync("orders", CancellationToken.None).ConfigureAwait(false) is null, "a reset position reads back as absent");
		}).ConfigureAwait(false);
	}

	// The document is the consumer's own type; the provider stores nothing of its own.
	private static async Task PersistenceAsync(Uri uri, HttpClient http, string prefix)
	{
		await using var provider = new OpenSearchPersistenceProvider(
			Client(uri),
			Options.Create(new OpenSearchPersistenceOptions { IndexPrefix = prefix + "-p-", RefreshPolicy = OpenSearchRefreshPolicy.Immediate }),
			new ConsoleLog<OpenSearchPersistenceProvider>());
		await StepAsync("persistence write", async () =>
			Soft(await provider.IndexAsync("orders", "d-1", new ProbeOrder { Reference = "o-1", Lines = 3 }, CancellationToken.None).ConfigureAwait(false), "the provider reports the document indexed")).ConfigureAwait(false);
		await RefreshAsync(http).ConfigureAwait(false);
		Classify("persistence provider document (consumer type)", await FirstSourceAsync(http, prefix + "-p-orders").ConfigureAwait(false), "reference", "lines");
		await StepAsync("persistence read", async () =>
		{
			var read = await provider.GetByIdAsync<ProbeOrder>("orders", "d-1", CancellationToken.None).ConfigureAwait(false);
			Soft(read is { Reference: "o-1", Lines: 3 }, $"the provider's read returns the document: reference={read?.Reference} lines={read?.Lines}");
		}).ConfigureAwait(false);
		await StepAsync("persistence search", async () =>
		{
			var found = await provider.SearchAsync<ProbeOrder>("orders", "reference:o-1", 10, CancellationToken.None).ConfigureAwait(false);
			Soft(found.Count == 1 && found[0].Reference == "o-1", "the provider's search returns the document, found " + found.Count);
		}).ConfigureAwait(false);
	}

	private static async Task ProjectionAsync(Uri uri, HttpClient http, string prefix)
	{
		var services = new ServiceCollection();
		_ = services.AddOptions();
		_ = services.Configure<OpenSearchProjectionStoreOptions>(typeof(ProbeOrder).FullName, o =>
		{
			o.NodeUri = uri.ToString();
			o.IndexName = prefix + "-projection";
		});
		await using var provider = services.BuildServiceProvider();
		var store = new OpenSearchProjectionStore<ProbeOrder>(
			Client(uri),
			provider.GetRequiredService<IOptionsMonitor<OpenSearchProjectionStoreOptions>>(),
			new ConsoleLog<OpenSearchProjectionStore<ProbeOrder>>());

		await StepAsync("projection upsert", () => store.UpsertAsync("p-1", new ProbeOrder { Reference = "o-1", Lines = 3 }, CancellationToken.None)).ConfigureAwait(false);
		await RefreshAsync(http).ConfigureAwait(false);
		Classify("projection document (consumer type)", await FirstSourceAsync(http, prefix + "-projection*").ConfigureAwait(false), "reference", "lines");
		await StepAsync("projection read", async () =>
		{
			var read = await store.GetByIdAsync("p-1", CancellationToken.None).ConfigureAwait(false);
			Soft(read is { Reference: "o-1", Lines: 3 }, $"the store's read returns the projection: reference={read?.Reference} lines={read?.Lines}");
		}).ConfigureAwait(false);
		await StepAsync("projection query", async () =>
		{
			var found = await store.QueryAsync(null, null, CancellationToken.None).ConfigureAwait(false);
			Soft(found.Count == 1 && found[0].Reference == "o-1", "the store's query returns the projection, found " + found.Count);
		}).ConfigureAwait(false);
		await StepAsync("projection count", async () =>
			Soft(await store.CountAsync(null, CancellationToken.None).ConfigureAwait(false) == 1, "the store's count is 1")).ConfigureAwait(false);
	}
#pragma warning restore IL2026, IL3050

	private static void Classify(string family, JsonElement? source, params string[] fields)
	{
		if (source is not { } document)
		{
			Soft(false, $"MEASURED {family}: NOT STORED (no document found)");
			return;
		}

		var missing = fields
			.Where(field => !document.TryGetProperty(field, out var value) || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
			.ToList();
		var state = missing.Count == 0 ? "stored whole" : missing.Count == fields.Length ? "STORED EMPTY" : "STORED PARTIAL, missing " + string.Join(",", missing);
		Soft(missing.Count == 0, $"MEASURED {family}: {state}: {Raw(source)}");
	}

	private static string Raw(JsonElement? source) => source is { } s ? s.GetRawText() : "(nothing)";

	private static void Soft(bool condition, string what)
	{
		if (condition)
		{
			_checks++;
			Console.WriteLine("ok: " + what);
		}
		else
		{
			_failures++;
			Console.WriteLine("NOT OK: " + what);
		}
	}

	private static async Task StepAsync(string name, Func<Task> step)
	{
		try
		{
			await step().ConfigureAwait(false);
		}
		catch (Exception ex)
		{
			var inner = ex.InnerException is { } i ? $" <- {i.GetType().FullName}: {i.Message}" : string.Empty;
			Soft(false, $"{name} threw {ex.GetType().FullName}: {ex.Message}{inner}".ReplaceLineEndings(" "));
		}
	}

	private static async Task RefreshAsync(HttpClient http)
	{
		using var response = await http.PostAsync(new Uri("/_refresh", UriKind.Relative), null).ConfigureAwait(false);
	}

	private static async Task<JsonElement?> FirstSourceAsync(HttpClient http, string index)
	{
		using var response = await http.GetAsync(new Uri($"/{index}/_search?size=1&ignore_unavailable=true", UriKind.Relative)).ConfigureAwait(false);
		if (!response.IsSuccessStatusCode)
		{
			return null;
		}

		using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false));
		return document.RootElement.TryGetProperty("hits", out var outer) && outer.TryGetProperty("hits", out var hits) && hits.GetArrayLength() > 0
			? hits[0].GetProperty("_source").Clone()
			: null;
	}
}

/// <summary>Prints warnings and errors the framework logs, so a write it swallowed is visible in the run.</summary>
internal sealed class ConsoleLog<T> : ILogger<T>
{
	public IDisposable? BeginScope<TState>(TState state)
		where TState : notnull => null;

	public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Error;

	public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
	{
		if (logLevel >= LogLevel.Error)
		{
			var line = $"log {logLevel}: {formatter(state, exception)} {exception?.GetType().Name}: {exception?.Message}".ReplaceLineEndings(" ");
			Console.WriteLine(line[..Math.Min(line.Length, 600)]);
		}
	}
}

/// <summary>A consumer's document type.</summary>
internal sealed class ProbeOrder
{
	public string Reference { get; set; } = string.Empty;

	public int Lines { get; set; }
}

internal sealed record ProbeView(string Id, int Count);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ProbeView))]
[JsonSerializable(typeof(ProbeOrder))]
internal sealed partial class ProbeJson : JsonSerializerContext;
