// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

using Excalibur.Compliance;
using Excalibur.Compliance.Erasure;
using Excalibur.Dispatch;
using Excalibur.Domain.Model;
using Excalibur.EventSourcing;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace PersonalDataEncryptionAotProbe;

/// <summary>
/// Runs as a published Native AOT executable. Builds a real event-sourcing host that asked for
/// crypto-shredding, writes events and a snapshot whose personal members carry a marker, and reads what the
/// store beneath the decorators holds.
/// </summary>
internal static class Probe
{
	private const string Marker = "MARKER-pii-7f3a";

	private static int _checks;

	public static async Task<int> Main()
	{
		// A managed run would prove nothing about what the trimmer kept.
		if (RuntimeFeature.IsDynamicCodeSupported)
		{
			Console.WriteLine("FAIL: dynamic code is supported; run the published native executable");
			return 2;
		}

		try
		{
			VerifyPublicFrameParsing();
			// CONTROL: with nothing asked for, the same read finds the marker, so its absence below is the
			// encryption's doing and not the probe's.
			await using (var plain = Host(requested: false, GoodJsonContext.Default, typeof(WithSubject)).BuildServiceProvider())
			{
				var atRest = await AppendAndReadBeneathAsync(plain, new WithSubject { SubjectId = "s-1", FullName = Marker }, typeof(WithSubject));
				Check(atRest.Contains(Marker, StringComparison.Ordinal), "control: with no encryption requested the stored event holds the marker");
			}

			await using (var provider = Host(requested: true, GoodJsonContext.Default, typeof(WithSubject), typeof(NoPersonalData)).BuildServiceProvider())
			{
				Prime(provider);
				await Validator(provider).StartAsync(CancellationToken.None).ConfigureAwait(false);
				Check(true, "a host whose registered event types can all be encrypted starts");

				var atRest = await AppendAndReadBeneathAsync(provider, new WithSubject { SubjectId = "s-1", FullName = Marker }, typeof(WithSubject));
				Console.WriteLine($"  stored event: {atRest[..Math.Min(atRest.Length, 160)]}");
				Check(!atRest.Contains(Marker, StringComparison.Ordinal), "the stored event does not hold the personal member's value");
				Check(atRest.Contains("EXCR1:", StringComparison.Ordinal), "the stored event holds an envelope in the personal member");
				Check(atRest.Contains("s-1", StringComparison.Ordinal), "the stored event still holds the non-personal member");
				using (var document = JsonDocument.Parse(atRest))
				{
					var marked = document.RootElement.GetProperty("fullName").GetString()!;
					var framed = Convert.FromBase64String(marked[EncryptedFieldBinding.StringEnvelopePrefix.Length..]);
					Check(framed.AsSpan().StartsWith(new byte[] { 0x45, 0x58, 0x43, 0x52, 0x00, 0x01 }),
						"the actual event field writer emits the versioned binary frame");
					Check(EncryptedData.TryParse(framed, out var envelope) && !string.IsNullOrEmpty(envelope.KeyGeneration),
						"the public generated parser reads the actual encrypted field's key generation");
				}

				var serializer = provider.GetRequiredService<IEventSerializer>();
				var loaded = await provider.GetRequiredKeyedService<IEventStore>("default").LoadAsync("agg-1", "Subject", CancellationToken.None);
				Check(((WithSubject)serializer.DeserializeEvent(loaded[0].EventData, typeof(WithSubject))).FullName == Marker,
					"read through the store a repository reads through, the member comes back");

				var given = serializer.SerializeEvent(new NoPersonalData { Note = "plain" });
				_ = await provider.GetRequiredKeyedService<IEventStore>("default").AppendAsync(
					"agg-2", "Subject", [new EventData("e-2", serializer.GetTypeName(typeof(NoPersonalData)), DateTimeOffset.UtcNow, given, null)], -1, CancellationToken.None);
				var untouched = await Beneath<IEventStore>(provider).LoadAsync("agg-2", "Subject", CancellationToken.None);
				Check(untouched[0].EventData.AsSpan().SequenceEqual(given), "an event type with no personal data is stored byte for byte as given");
				await VerifyBatchIdentitiesAsync(provider).ConfigureAwait(false);
			}

			await RefusedAsync(WithoutSubjectJsonContext.Default, typeof(WithoutSubject), new WithoutSubject { FullName = Marker }, nameof(WithoutSubject.FullName));
			await RefusedAsync(WithNestedJsonContext.Default, typeof(WithNested), new WithNested { SubjectId = "s-1", Address = new Address { Street = Marker } }, nameof(WithNested.Address));

			var declared = Host(requested: true, WithoutSubjectJsonContext.Default, typeof(WithoutSubject));
			declared.StorePersonalDataUnencrypted<WithoutSubject>();
			await using (var provider = declared.BuildServiceProvider())
			{
				Prime(provider);
				await Validator(provider).StartAsync(CancellationToken.None).ConfigureAwait(false);
				var atRest = await AppendAndReadBeneathAsync(provider, new WithoutSubject { FullName = Marker }, typeof(WithoutSubject));
				Check(atRest.Contains(Marker, StringComparison.Ordinal), "a type the host declared as stored unencrypted is stored, in the clear");
			}

			var withSnapshots = Host(requested: true, GoodJsonContext.Default, static s => s.AddInMemoryEventStore().AddInMemorySnapshotStore(), typeof(WithSubject));
			await using (var provider = withSnapshots.BuildServiceProvider())
			{
				Prime(provider);
				await Validator(provider).StartAsync(CancellationToken.None).ConfigureAwait(false);
				var state = Encoding.UTF8.GetBytes($"{{\"FullName\":\"{Marker}\"}}");
				var written = provider.GetRequiredKeyedService<ISnapshotStore>("default");
				await written.SaveSnapshotAsync(Snapshot.Create("agg-1", 1, state, "Subject"), CancellationToken.None);
				var beneath = await Beneath<ISnapshotStore>(provider).GetLatestSnapshotAsync("agg-1", "Subject", CancellationToken.None);
				Check(!Encoding.UTF8.GetString(beneath!.Data.Span).Contains(Marker, StringComparison.Ordinal), "the stored snapshot does not hold the marker");
				var read = await written.GetLatestSnapshotAsync("agg-1", "Subject", CancellationToken.None);
				Check(read!.Data.Span.SequenceEqual(state), "the snapshot read back is the state that was saved");
				await VerifySnapshotFramesAsync(provider, beneath.Data.ToArray(), state).ConfigureAwait(false);
			}

			Console.WriteLine($"PASS: {_checks} checks");
			return 0;
		}
		catch (Exception ex)
		{
			Console.WriteLine($"FAIL after {_checks} checks: {ex.GetType().Name}: {ex.Message}");
			return 1;
		}
	}

	private static void VerifyPublicFrameParsing()
	{
		// Permanent historical bytes: this fixture must not call the current writer or serializer.
		byte[] legacy = """
			EXCR{"Ciphertext":"AQID","KeyId":"legacy-key","KeyVersion":7,"KeyGeneration":"legacy-generation","Algorithm":0,"Iv":"BAUG","FormatVersion":2}
			"""u8.ToArray();
		Check(EncryptedData.TryParse(legacy, out var envelope), "the public parser accepts the fixed legacy frame in native code");
		Check(envelope is { KeyId: "legacy-key", KeyVersion: 7, KeyGeneration: "legacy-generation", FormatVersion: 2 }
			&& envelope.Ciphertext.AsSpan().SequenceEqual(new byte[] { 1, 2, 3 }),
			"legacy metadata and ciphertext are preserved independently of framing version");
		foreach (var invalid in InvalidFrames(legacy[4..]))
		{
			Check(EncryptedData.IsFieldEncrypted(invalid), "unsupported or incomplete frames remain marked as encrypted");
			Check(!EncryptedData.TryParse(invalid, out var rejected) && rejected is null,
				"the public parser refuses unsupported or incomplete frames without throwing");
		}
	}

	private static async Task VerifySnapshotFramesAsync(IServiceProvider provider, byte[] current, byte[] state)
	{
		Check(current.AsSpan().StartsWith(new byte[] { 0x45, 0x58, 0x43, 0x52, 0x00, 0x01 }),
			"the actual snapshot writer emits the versioned binary frame");
		Check(EncryptedData.TryParse(current, out var envelope) && !string.IsNullOrEmpty(envelope.KeyId),
			"the public parser reads the actual AES snapshot envelope");
		var inner = Beneath<ISnapshotStore>(provider);
		var decorated = provider.GetRequiredKeyedService<ISnapshotStore>("default");
		// Preserve the real AES ciphertext body already successfully decrypted above. Only its frame changes.
		byte[] legacy = [0x45, 0x58, 0x43, 0x52, .. current[6..]];
		await inner.SaveSnapshotAsync(Snapshot.Create("legacy-frame", 1, legacy, "Subject"), CancellationToken.None).ConfigureAwait(false);
		var legacyRead = await decorated.GetLatestSnapshotAsync("legacy-frame", "Subject", CancellationToken.None).ConfigureAwait(false);
		Check(legacyRead is not null && legacyRead.Data.Span.SequenceEqual(state), "a real AES snapshot remains readable in permanent legacy framing");

		await inner.SaveSnapshotAsync(Snapshot.Create("plain-frame", 1, state, "Subject"), CancellationToken.None).ConfigureAwait(false);
		var plainRead = await decorated.GetLatestSnapshotAsync("plain-frame", "Subject", CancellationToken.None).ConfigureAwait(false);
		Check(plainRead is not null && plainRead.Data.Span.SequenceEqual(state), "an unmarked pre-encryption snapshot remains plaintext");

		var ordinal = 0;
		foreach (var invalid in InvalidFrames(current[6..]))
		{
			var id = "invalid-frame-" + ordinal++;
			await inner.SaveSnapshotAsync(Snapshot.Create(id, 1, invalid, "Subject"), CancellationToken.None).ConfigureAwait(false);
			var error = await CaughtAsync(async () =>
			{
				_ = await decorated.GetLatestSnapshotAsync(id, "Subject", CancellationToken.None).ConfigureAwait(false);
			}).ConfigureAwait(false);
			Check(error is EncryptionException, "the public snapshot reader refuses the marked invalid frame");
			var persisted = await inner.GetLatestSnapshotAsync(id, "Subject", CancellationToken.None).ConfigureAwait(false);
			Check(persisted is not null && persisted.Data.Span.SequenceEqual(invalid), "refusing a snapshot frame leaves its persisted bytes unchanged");
		}
	}

	private static byte[][] InvalidFrames(byte[] validBody) =>
	[
		[0x45, 0x58, 0x43, 0x52, 0x00, 0xFF, .. validBody],
		[0x45, 0x58, 0x43, 0x52, 0x00],
		[0x45, 0x58, 0x43, 0x52, 0x00, 0x01],
	];

	private static async Task VerifyBatchIdentitiesAsync(IServiceProvider provider)
	{
		var serializer = provider.GetRequiredService<IEventSerializer>();
		var store = provider.GetRequiredKeyedService<IEventStore>("default");
		var first = new WithSubject
		{
			EventId = "batch-event", OccurredAt = DateTimeOffset.UnixEpoch, SubjectId = "batch-subject", FullName = Marker
		};
		var encoded = new EventData(first.EventId, serializer.GetTypeName(typeof(WithSubject)), first.OccurredAt,
			serializer.SerializeEvent(first), null);

		foreach (var sameInstance in new[] { true, false })
		{
			var stream = sameInstance ? "duplicate-instance" : "duplicate-payload";
			var duplicate = sameInstance ? encoded : new EventData(first.EventId, encoded.EventType, first.OccurredAt,
				serializer.SerializeEvent(first with { FullName = "different-personal-value" }), null);
			var error = await CaughtAsync(async () =>
			{
				_ = await store.AppendAsync(stream, "Subject", [encoded, duplicate], -1, CancellationToken.None).ConfigureAwait(false);
			}).ConfigureAwait(false);
			Check(error is ArgumentException { ParamName: "events" }, $"{stream}: duplicate event identities are refused");
			var rows = await Beneath<IEventStore>(provider).LoadAsync(stream, "Subject", CancellationToken.None).ConfigureAwait(false);
			Check(rows.Count == 0, $"{stream}: the refused batch leaves the underlying stream empty");
		}

		var second = first with { EventId = "BATCH-EVENT" };
		var distinct = new EventData(second.EventId, encoded.EventType, second.OccurredAt, serializer.SerializeEvent(second), null);
		var result = await store.AppendAsync("distinct-batch", "Subject", [encoded, distinct], -1, CancellationToken.None).ConfigureAwait(false);
		Check(result.Success, "case-distinct event identities remain valid");
		var written = await Beneath<IEventStore>(provider).LoadAsync("distinct-batch", "Subject", CancellationToken.None).ConfigureAwait(false);
		Check(written.Count == 2 && written[0].EventId == first.EventId && written[1].EventId == second.EventId
			&& written[0].Version == 0 && written[1].Version == 1, "the valid batch preserves identity, order and contiguous versions");
		Check(written.All(row => !Encoding.UTF8.GetString(row.EventData).Contains(Marker, StringComparison.Ordinal)),
			"both valid batch events are encrypted at rest");
	}

	/// <summary> A type whose personal member cannot be encrypted is refused at the write and at start-up, by name. </summary>
	private static async Task RefusedAsync(JsonSerializerContext context, Type eventType, IDomainEvent @event, string member)
	{
		await using var provider = Host(requested: true, context, eventType).BuildServiceProvider();
		Prime(provider);

		var atStart = await CaughtAsync(() => Validator(provider).StartAsync(CancellationToken.None)).ConfigureAwait(false);
		Check(atStart is InvalidOperationException && atStart.Message.Contains(eventType.Name, StringComparison.Ordinal)
			&& atStart.Message.Contains(member, StringComparison.Ordinal),
			$"{eventType.Name}: the host is refused at start-up, naming the type and '{member}'");

		var atWrite = await CaughtAsync(() => AppendAndReadBeneathAsync(provider, @event, eventType)).ConfigureAwait(false);
		Check(atWrite is EncryptionException && atWrite.Message.Contains(member, StringComparison.Ordinal),
			$"{eventType.Name}: the write is refused, naming '{member}'");
		var stored = await Beneath<IEventStore>(provider).LoadAsync("agg-1", "Subject", CancellationToken.None);
		Check(stored.Count == 0, $"{eventType.Name}: the refused write stored nothing");
	}

	private static async Task<Exception?> CaughtAsync(Func<Task> action)
	{
		try
		{
			await action().ConfigureAwait(false);
			return null;
		}
		catch (Exception ex)
		{
			return ex;
		}
	}

	private static ServiceCollection Host(bool requested, JsonSerializerContext context, params Type[] eventTypes) =>
		Host(requested, context, static s => s.AddInMemoryEventStore(), eventTypes);

	// The serializer registers every type its context names as an event type, so each composition gets a
	// context naming only the types that composition is about.
	private static ServiceCollection Host(bool requested, JsonSerializerContext context, Action<IServiceCollection> stores, params Type[] eventTypes)
	{
		var services = new ServiceCollection();
		services.AddLogging();
		services.AddAotEventSerializer(context);
		services.AddDataSubjectHashing();
		services.Configure<DataSubjectHashingOptions>(static o => o.Pepper = "probe-pepper-0123456789abcdef0123456789ab");
		services.AddEncryption(static b => b.UseInMemoryKeyManagement("probe").SetAsPrimary("probe"));
		services.AddSingleton<IKeyManagementAdmin>(static sp => (IKeyManagementAdmin)sp.GetRequiredService<IKeyManagementProvider>());
		stores(services);
		services.AddExcalibur(excalibur => excalibur.AddEventSourcing(events => _ = events.RegisterEventTypes(eventTypes)));
		if (requested)
		{
			// Encryption at rest with no erasure subsystem: the smallest composition that encrypts.
			services.AddCryptoShreddingWithoutErasure();
			services.AddEventSourcingCryptoShredding();
		}

		return services;
	}

	private static void Prime(IServiceProvider provider)
	{
		_ = provider.GetServices<IEncryptionProvider>().ToList();
		provider.GetRequiredService<IEncryptionProviderRegistry>().SetPrimary("probe");
	}

	private static IHostedService Validator(IServiceProvider provider) =>
		provider.GetServices<IHostedService>().Single(static h => h.GetType().Name == "CryptoShreddingWiringValidator");

	/// <summary> The store underneath every decorator: what is at rest. </summary>
	private static TStore Beneath<TStore>(IServiceProvider provider)
		where TStore : class
	{
		object store = provider.GetRequiredKeyedService<TStore>("default");
		while (store is IStoreDecorator decorator)
		{
			store = decorator.InnerStore;
		}

		return (TStore)store;
	}

	private static async Task<string> AppendAndReadBeneathAsync(IServiceProvider provider, IDomainEvent @event, Type eventType)
	{
		Prime(provider);
		var serializer = provider.GetRequiredService<IEventSerializer>();
		_ = await provider.GetRequiredKeyedService<IEventStore>("default").AppendAsync(
			"agg-1",
			"Subject",
			[new EventData(@event.EventId, serializer.GetTypeName(eventType), @event.OccurredAt, serializer.SerializeEvent(@event), null)],
			-1,
			CancellationToken.None);
		var stored = await Beneath<IEventStore>(provider).LoadAsync("agg-1", "Subject", CancellationToken.None);
		return Encoding.UTF8.GetString(stored[0].EventData);
	}

	private static void Check(bool condition, string name)
	{
		if (!condition)
		{
			throw new InvalidOperationException("check failed: " + name);
		}

		_checks++;
		Console.WriteLine("  ok: " + name);
	}
}

internal abstract record ProbeEvent : IDomainEvent
{
	public string EventId { get; init; } = Guid.NewGuid().ToString();

	public DateTimeOffset OccurredAt { get; init; } = DateTimeOffset.UtcNow;

	public IDictionary<string, object>? Metadata { get; init; }
}

[MessageName("Probe.WithSubject")]
internal sealed record WithSubject : ProbeEvent
{
	[DataSubjectId]
	public string SubjectId { get; init; } = string.Empty;

	[PersonalData]
	public string? FullName { get; init; }
}

[MessageName("Probe.WithoutSubject")]
internal sealed record WithoutSubject : ProbeEvent
{
	[PersonalData]
	public string? FullName { get; init; }
}

[MessageName("Probe.WithNested")]
internal sealed record WithNested : ProbeEvent
{
	[DataSubjectId]
	public string SubjectId { get; init; } = string.Empty;

	[PersonalData]
	public Address? Address { get; init; }
}

[MessageName("Probe.NoPersonalData")]
internal sealed record NoPersonalData : ProbeEvent
{
	public string? Note { get; init; }
}

internal sealed record Address
{
	public string? Street { get; init; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(WithSubject))]
[JsonSerializable(typeof(NoPersonalData))]
internal sealed partial class GoodJsonContext : JsonSerializerContext;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(WithoutSubject))]
internal sealed partial class WithoutSubjectJsonContext : JsonSerializerContext;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(WithNested))]
internal sealed partial class WithNestedJsonContext : JsonSerializerContext;
