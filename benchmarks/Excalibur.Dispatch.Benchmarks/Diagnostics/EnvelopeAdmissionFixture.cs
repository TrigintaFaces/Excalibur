// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Delivery.Handlers;
using Excalibur.Dispatch.Delivery.Registry;
using Excalibur.Dispatch.Serialization;
using Excalibur.Dispatch.Transport;
using Excalibur.Dispatch.Transport.Abstractions;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Excalibur.Dispatch.Benchmarks.Diagnostics;

/// <summary>
/// A broker-boundary fixture around the actual protected receiver and inbound pump. It never decorates
/// IDispatcher: its activation counter returns the exact object produced by the original registration.
/// </summary>
internal sealed class EnvelopeAdmissionFixture : IAsyncDisposable
{
	private const string TransportName = "envelope-admission-benchmark";
	private readonly EnvelopeAdmissionCase _case;
	private readonly EnvelopeAdmissionExpectation _expectation;
	private readonly bool _acknowledgeUnhandled;
	private readonly bool _malformed;
	private readonly bool _unknownOuter;
	private readonly bool _duplicates;
	private readonly AdmissionCounters _counters;
	private readonly AdmissionReceiver _receiver;
	private readonly AdmissionProtector _protector;
	private readonly ServiceProvider _provider;
	private readonly byte[] _plaintext;
	private readonly byte[] _ciphertext;
	private readonly string _expectedData;
	private readonly AdmissionStopControlLogger? _stopControl;
	private TransportInboundPump? _pump;
	private int _messages;
	private int _generation;
	private long _started;
	private long _drained;
	private bool _warmed;
	private bool _runSucceeded;

	private EnvelopeAdmissionFixture(EnvelopeAdmissionCase @case, EnvelopeAdmissionExpectation expectation,
		bool storeBacked, bool acknowledgeUnhandled, bool malformed, bool unknownOuter, bool duplicates,
		EnvelopeAdmissionIntegrityMutation mutation, AdmissionCounters counters,
		AdmissionReceiver receiver, AdmissionProtector protector)
	{
		_case = @case;
		_expectation = expectation;
		_acknowledgeUnhandled = acknowledgeUnhandled;
		_malformed = malformed;
		_unknownOuter = unknownOuter;
		_duplicates = duplicates;
		_counters = counters;
		_receiver = receiver;
		_protector = protector;
		_stopControl = mutation is EnvelopeAdmissionIntegrityMutation.FaultedExecute or EnvelopeAdmissionIntegrityMutation.UndrainedExecute
			? new AdmissionStopControlLogger(mutation) : null;

		// Construct the framed wire corpus without calling Deserialize or initializing its type metadata.
		// The cold window begins AFTER fixture construction; crypto/provider startup is reported separately.
		_expectedData = new string('x', @case.PayloadBytes - 12);
		_plaintext = new byte[@case.PayloadBytes];
		_plaintext[0] = SerializerIds.SystemTextJson;
		var written = Encoding.UTF8.GetBytes("{\"Data\":\"" + _expectedData + "\"}", _plaintext.AsSpan(1));
		Require(written + 1 == @case.PayloadBytes, "The wire payload size must match the case exactly.");
		if (malformed)
		{
			_plaintext.AsSpan(1).Fill(0xff);
		}
		_ciphertext = _protector.Encrypt(_plaintext);

		MessageTypeRegistry.RegisterType<AdmissionAcceptedEvent>();
		MessageTypeRegistry.RegisterType<AdmissionUnhandledEvent>();
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddSingleton(_counters);
		PrecompiledDirectDispatchRegistry.RegisterEventHandler<AdmissionAcceptedEvent, AdmissionAcceptedHandler>();
		_ = services.AddScoped<IEventHandler<AdmissionAcceptedEvent>, AdmissionAcceptedHandler>();
		RegisterUnrelatedHandlers(services, @case.UnrelatedHandlerKeys);
		if (storeBacked)
		{
			_ = services.AddInMemoryInboxStore();
		}
		_ = services.AddDispatch(builder =>
		{
			if (@case.Profile == EnvelopeAdmissionProfile.InboxDefault)
			{
				_ = builder.UseInbox();
				if (storeBacked)
				{
					_ = builder.WithInboxMode();
				}
			}
		});
		if (@case.Profile == EnvelopeAdmissionProfile.LocalRouting)
		{
			_ = services.AddDispatchRouting();
		}

		_ = services.AddPluggableSerializer(SerializerIds.SystemTextJson,
			SystemTextJsonSerializer.Create(EnvelopeAdmissionJsonContext.Default), setAsCurrent: true);
		_ = services.AddSingleton<IPayloadSerializer>(sp => new CountingPayloadSerializer(
			new PayloadSerializer(sp.GetRequiredService<ISerializerRegistry>(), NullLogger<PayloadSerializer>.Instance), _counters));
		_ = services.AddSingleton<ITransportPayloadProtector>(_protector);
		_ = services.AddKeyedSingleton<ITransportReceiver>(TransportName, (sp, _) =>
		{
			ITransportReceiver receiver = new PayloadRestoringTransportReceiver(_receiver, sp);
			return unknownOuter ? new OpaqueReceiver(receiver) : receiver;
		});
		_ = services.AddTransportInboundPump(TransportName, options =>
		{
			options.MaxConcurrentMessages = 1;
			options.MaxDeliveryAttempts = 1;
			options.ProcessingTimeout = TimeSpan.FromSeconds(10);
			options.AcknowledgeUnhandledMessages = acknowledgeUnhandled;
			options.Tenancy = EndpointTenancy.PerEndpoint;
			options.TenantId = "benchmark-tenant";
		});

		var descriptor = services.Last(static item => item.ServiceType == typeof(IDispatcher));
		var originalFactory = descriptor.ImplementationFactory
			?? throw new InvalidOperationException("Reinspect dispatcher registration before changing this fixture.");
		_ = services.Remove(descriptor);
		((IServiceCollection)services).Add(ServiceDescriptor.Describe(typeof(IDispatcher), sp =>
		{
			_counters.RecordDispatcherActivation();
			var dispatcher = originalFactory(sp);
			Require(dispatcher.GetType() == typeof(Excalibur.Dispatch.Delivery.Dispatcher),
				"The benchmark must retain the actual standard Dispatcher, not a decorator.");
			return dispatcher;
		}, descriptor.Lifetime));
		_provider = services.BuildServiceProvider();
	}

	public static async Task<EnvelopeAdmissionFixture> CreateAsync(EnvelopeAdmissionCase @case, int messages,
		bool warm, EnvelopeAdmissionExpectation expectation, bool storeBacked = false,
		bool acknowledgeUnhandled = false, bool malformed = false, bool unknownOuter = false,
		bool duplicates = false, bool directReceive = false,
		EnvelopeAdmissionIntegrityMutation mutation = EnvelopeAdmissionIntegrityMutation.None)
	{
		var counters = new AdmissionCounters();
		var receiver = new AdmissionReceiver(counters, mutation == EnvelopeAdmissionIntegrityMutation.DuplicateAfterFinalSettlement);
		AdmissionProtector? protector = null;
		EnvelopeAdmissionFixture? fixture = null;
		try
		{
			protector = new AdmissionProtector(counters);
			fixture = new EnvelopeAdmissionFixture(@case, expectation, storeBacked,
				acknowledgeUnhandled, malformed, unknownOuter, duplicates, mutation, counters, receiver, protector);
			if (warm)
			{
				await fixture.PreparePumpAsync(1).ConfigureAwait(false);
				await fixture.RunAsync().ConfigureAwait(false);
				_ = fixture.Verify("primer");
				fixture._pump!.Dispose();
				fixture._pump = null;
				fixture._counters.Reset();
				fixture._warmed = true;
			}

			fixture.PrepareCorpus(messages);
			if (!directReceive)
			{
				await fixture.StartPumpAsync().ConfigureAwait(false);
			}
			if (!warm)
			{
				Require(fixture._counters.DispatcherFactoryActivations == 0,
					"Cold setup activated IDispatcher before the first receive.");
			}
			return fixture;
		}
		catch
		{
			if (fixture is not null)
			{
				await fixture.DisposeAsync().ConfigureAwait(false);
			}
			else
			{
				// Construction can fail before a container or its keyed outer receiver exists.
				await receiver.DisposeAsync().ConfigureAwait(false);
				protector?.Dispose();
			}
			throw;
		}
	}

	public async Task RunAsync()
	{
		Require(_pump is not null, "This fixture was prepared for direct receive.");
		var execution = _pump!.ExecuteTask ?? throw new InvalidOperationException("The pump did not start an execution task.");
		_started = Stopwatch.GetTimestamp();
		_receiver.Release();
		try
		{
			await _receiver.Settled.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
		}
		finally
		{
			// Ack returns before the pump's finally releases permits and finishes its tracked task.
			// Joining the actual pump keeps that work inside this invocation, including allocation measurement.
			using var stop = new CancellationTokenSource(_stopControl?.HoldsExecution == true
				? TimeSpan.FromMilliseconds(250) : TimeSpan.FromSeconds(30));
			await _pump!.StopAsync(stop.Token).ConfigureAwait(false);
			// BackgroundService.StopAsync suppresses ExecuteTask failure and stop-token cancellation.
			// It is a stop request, not proof of successful completion. Await the real task independently.
			await execution.WaitAsync(stop.Token).ConfigureAwait(false);
			Require(execution.IsCompletedSuccessfully, "The pump execution did not complete successfully.");
			_drained = Stopwatch.GetTimestamp();
		}
		_runSucceeded = true;
	}

	public EnvelopeAdmissionMeasurement Verify(string name)
	{
		Require(_runSucceeded && _drained >= _started && _started != 0, "No successful drained receive measurement is available.");
		Require(_pump?.ExecuteTask?.IsCompletedSuccessfully == true, "The pump execution has not completed successfully.");
		_receiver.VerifyNoDuplicateSettlements();
		var earlyValidation = _case.Scenario is EnvelopeAdmissionScenario.InvalidType or EnvelopeAdmissionScenario.WrongTenant;
		var earlyUnhandled = _case is { Profile: EnvelopeAdmissionProfile.Bare, Scenario: EnvelopeAdmissionScenario.UnhandledEvent };
		var skipRestoration = _expectation == EnvelopeAdmissionExpectation.Admission && !_unknownOuter
			&& (earlyValidation || earlyUnhandled);
		// An opaque outer decorator still restores on ReceiveAsync. It does not disable the processor's
		// independent admission proof, so an eligible unhandled message can still skip deserialization.
		var skipDeserialization = earlyValidation || _expectation == EnvelopeAdmissionExpectation.Admission && earlyUnhandled;
		var expectedRestores = skipRestoration ? 0 : _messages;
		var expectedReads = skipDeserialization ? 0 : _messages;
		var expectedHandled = _case.Scenario == EnvelopeAdmissionScenario.Accepted && !_malformed
			? (_duplicates ? 1 : _messages) : 0;
		var acknowledges = _case.Scenario == EnvelopeAdmissionScenario.Accepted && !_malformed
			|| _case.Scenario == EnvelopeAdmissionScenario.UnhandledEvent && _acknowledgeUnhandled && (!_malformed || skipDeserialization);
		var counts = _counters.Snapshot();
		Require(counts.Restores == expectedRestores, $"{name}: restores {counts.Restores}, expected {expectedRestores}.");
		Require(counts.Deserializations == expectedReads, $"{name}: deserializations {counts.Deserializations}, expected {expectedReads}.");
		Require(counts.Handled == expectedHandled, $"{name}: handler calls {counts.Handled}, expected {expectedHandled}.");
		Require(counts.Acknowledgements == (acknowledges ? _messages : 0), $"{name}: unexpected acknowledgement count.");
		Require(counts.DeadLetters == (acknowledges ? 0 : _messages), $"{name}: unexpected dead-letter count.");
		Require(counts.Requeues == 0, $"{name}: a retry is not a successful benchmark outcome.");
		var expectedActivations = _warmed || earlyValidation
			|| (_malformed && _expectation == EnvelopeAdmissionExpectation.Baseline) ? 0 : 1;
		Require(counts.DispatcherFactoryActivations == expectedActivations,
			$"{name}: dispatcher factory activations {counts.DispatcherFactoryActivations}, expected {expectedActivations}.");
		if (!acknowledges)
		{
			var reasonFragment = _case.Scenario switch
			{
				EnvelopeAdmissionScenario.InvalidType => "not a registered Dispatch message",
				EnvelopeAdmissionScenario.WrongTenant => "but the endpoint serves",
				_ when _malformed && !skipDeserialization => "payload did not deserialize",
				_ => "no handler is registered",
			};
			_receiver.VerifyDeadLetterReasons(reasonFragment);
		}
		if (expectedHandled > 0)
		{
			for (var index = 0; index < expectedHandled; index++)
			{
				Require(string.Equals(_counters.GetHandledPayload(index), _expectedData, StringComparison.Ordinal),
					$"{name}: handler call {index} did not receive the intact decrypted payload.");
			}
		}

		// Diagnostics run AFTER measurement. In particular, do not resolve this registry during cold setup.
		var keys = _provider.GetRequiredService<IHandlerRegistry>().GetAll()
			.Select(static entry => entry.MessageType).Distinct().Count();
		Require(keys == _case.UnrelatedHandlerKeys + 1, $"{name}: the registry population differs from the intended case.");
		return new(name, _expectation.ToString(), _case, _messages, _plaintext.Length, _ciphertext.Length, keys,
			_case.Scenario != EnvelopeAdmissionScenario.InvalidType && typeof(AdmissionAcceptedEvent).IsSealed && typeof(AdmissionUnhandledEvent).IsSealed,
			Stopwatch.GetElapsedTime(_started, _receiver.FirstSettlementTimestamp).TotalMilliseconds,
			Stopwatch.GetElapsedTime(_started, _drained).TotalMilliseconds, counts);
	}

	public async Task<EnvelopeAdmissionCounts> VerifyDirectReceiveAsync()
	{
		_receiver.Release();
		using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
		var outer = _provider.GetRequiredKeyedService<ITransportReceiver>(TransportName);
		var batch = await outer.ReceiveAsync(1, timeout.Token).ConfigureAwait(false);
		Require(batch.Count == 1 && batch[0].Body.Span.SequenceEqual(_plaintext), "Direct receive did not restore the body.");
		var counts = _counters.Snapshot();
		Require(counts.Restores == 1 && counts.Deserializations == 0 && counts.Handled == 0
			&& counts.DispatcherFactoryActivations == 0, "Direct receive changed its dispatch/restoration boundary.");
		return counts;
	}

	internal static async Task<IReadOnlyList<EnvelopeAdmissionIntegrityControl>> VerifyIntegrityControlsAsync(
		EnvelopeAdmissionExpectation expectation)
	{
		var results = new List<EnvelopeAdmissionIntegrityControl>();
		foreach (var mutation in new[]
		{
			EnvelopeAdmissionIntegrityMutation.DuplicateAfterFinalSettlement,
			EnvelopeAdmissionIntegrityMutation.FaultedExecute,
			EnvelopeAdmissionIntegrityMutation.UndrainedExecute,
		})
		{
			var @case = new EnvelopeAdmissionCase(EnvelopeAdmissionProfile.Bare, EnvelopeAdmissionScenario.Accepted, 256);
			await using var fixture = await CreateAsync(@case, 1, warm: false, expectation, mutation: mutation).ConfigureAwait(false);
			try
			{
				Exception? executionError = null;
				try
				{
					await fixture.RunAsync().ConfigureAwait(false);
				}
				catch (Exception exception)
				{
					executionError = exception;
				}

				Exception? receiptError = null;
				try
				{
					_ = fixture.Verify(mutation.ToString());
				}
				catch (InvalidOperationException exception)
				{
					receiptError = exception;
				}

				var execution = fixture._pump!.ExecuteTask!;
				var reached = mutation == EnvelopeAdmissionIntegrityMutation.DuplicateAfterFinalSettlement
					? fixture._receiver.DuplicateSettlements == 1 : fixture._stopControl!.Reached;
				Require(reached, $"Integrity control {mutation} never reached its injection point.");
				Require(receiptError is not null, $"Integrity control {mutation} produced an accepted receipt.");
				switch (mutation)
				{
					case EnvelopeAdmissionIntegrityMutation.DuplicateAfterFinalSettlement:
						Require(executionError is null && execution.IsCompletedSuccessfully && fixture._drained != 0
							&& receiptError!.Message.Contains("settled twice", StringComparison.Ordinal),
							"The duplicate control did not fail specifically at the post-drain duplicate ledger.");
						break;
					case EnvelopeAdmissionIntegrityMutation.FaultedExecute:
						Require(executionError is AdmissionPumpStopFault && execution.IsFaulted && fixture._drained == 0,
							"The fault control did not observe the actual faulted ExecuteTask.");
						break;
					case EnvelopeAdmissionIntegrityMutation.UndrainedExecute:
						Require(executionError is OperationCanceledException && !execution.IsCompleted && fixture._drained == 0,
							"The timeout control did not refuse the actual incomplete ExecuteTask.");
						break;
				}
				results.Add(new(mutation.ToString(), reached, ReceiptRefused: true,
					execution.Status.ToString(), fixture._receiver.DuplicateSettlements));
			}
			finally
			{
				// A held stop logger is an intentional incomplete ExecuteTask, not a leaked worker.
				// Release it before DisposeAsync performs its independently bounded completion check.
				fixture._stopControl?.Release();
			}
		}
		return results;
	}

	public async ValueTask DisposeAsync()
	{
		_stopControl?.Release();
		if (_pump is not null)
		{
			using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
			await _pump.StopAsync(stop.Token).ConfigureAwait(false);
			if (_pump.ExecuteTask is { IsCompleted: false } execution)
			{
				await execution.WaitAsync(stop.Token).ConfigureAwait(false);
			}
			_pump.Dispose();
			_pump = null;
		}
		try
		{
			await _provider.DisposeAsync().ConfigureAwait(false);
		}
		finally
		{
			// The fixture owns this receiver even if the keyed decorator was never resolved. Its no-op
			// disposal is idempotent when a resolved outer receiver has already forwarded disposal.
			await _receiver.DisposeAsync().ConfigureAwait(false);
			_protector.Dispose();
		}
	}

	private async Task PreparePumpAsync(int messages)
	{
		PrepareCorpus(messages);
		await StartPumpAsync().ConfigureAwait(false);
	}

	private Task StartPumpAsync()
	{
		_pump = new TransportInboundPump(TransportName, _provider,
			_provider.GetRequiredService<IOptionsMonitor<TransportConsumerOptions>>(),
			TimeProvider.System, _stopControl is null ? NullLogger<TransportInboundPump>.Instance : _stopControl);
		return _pump.StartAsync(CancellationToken.None);
	}

	private void PrepareCorpus(int messages)
	{
		_messages = messages;
		_generation++;
		_started = 0;
		_drained = 0;
		_runSucceeded = false;
		// Retain each handled payload for full verification AFTER the measured batch, rather than doing
		// a payload-sized comparison inside the handler. This retention is identical before and after.
		_counters.PreparePayloadVerification(messages);
		var batch = new TransportReceivedMessage[messages];
		for (var index = 0; index < messages; index++)
		{
			batch[index] = new TransportReceivedMessage
			{
				DeliveryId = $"delivery-{_generation}-{index}",
				MessageId = $"message-{_generation}-{(_duplicates ? 0 : index)}",
				DeliveryCount = 1,
				Body = _ciphertext,
				MessageType = _case.Scenario switch
				{
					EnvelopeAdmissionScenario.UnhandledEvent => "bench.envelope-admission.unhandled",
					EnvelopeAdmissionScenario.InvalidType => "bench.envelope-admission.unknown-type",
					_ => "bench.envelope-admission.accepted",
				},
				Properties = new Dictionary<string, object>(StringComparer.Ordinal)
				{
					["DispatchEncryption"] = AdmissionProtector.Marker,
					["tenant-id"] = _case.Scenario == EnvelopeAdmissionScenario.WrongTenant ? "different-tenant" : "benchmark-tenant",
				},
				ProviderData = new Dictionary<string, object>(StringComparer.Ordinal) { ["benchmark-index"] = index },
			};
		}
		_receiver.Reset(batch);
	}

	private static void RegisterUnrelatedHandlers(IServiceCollection services, int count)
	{
		Type[] markers = [typeof(byte), typeof(sbyte), typeof(short), typeof(ushort), typeof(int), typeof(uint),
			typeof(long), typeof(ulong), typeof(float), typeof(double), typeof(decimal), typeof(bool),
			typeof(char), typeof(string), typeof(Guid), typeof(object)];
		Require(count is >= 0 and <= 256, "Unrelated handler population is bounded at 256.");
		for (var index = 0; index < count; index++)
		{
			var arguments = new[] { markers[index / 16], markers[index % 16] };
			var messageType = typeof(AdmissionUnrelatedEvent<,>).MakeGenericType(arguments);
			var handlerType = typeof(AdmissionUnrelatedHandler<,>).MakeGenericType(arguments);
			_ = services.AddScoped(typeof(IEventHandler<>).MakeGenericType(messageType), handlerType);
		}
	}

	private static void Require(bool condition, string message)
	{
		if (!condition)
		{
			throw new InvalidOperationException(message);
		}
	}

	private sealed class OpaqueReceiver(ITransportReceiver inner) : DelegatingTransportReceiver(inner);

	private sealed class AdmissionPumpStopFault() : Exception("Injected pump ExecuteTask failure after final settlement.");

	private sealed class AdmissionStopControlLogger(EnvelopeAdmissionIntegrityMutation mutation) : ILogger<TransportInboundPump>
	{
		private readonly EnvelopeAdmissionIntegrityMutation _mutation = mutation;
		private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
		private int _reached;
		public bool HoldsExecution => _mutation == EnvelopeAdmissionIntegrityMutation.UndrainedExecute;
		public bool Reached => Volatile.Read(ref _reached) != 0;
		public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
		public bool IsEnabled(LogLevel logLevel) => logLevel == LogLevel.Information;
		public void Release() => _ = _release.TrySetResult();

		public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
			Func<TState, Exception?, string> formatter)
		{
			if (eventId.Id != TransportAbstractionsEventId.PumpStopped)
			{
				return;
			}
			_ = Interlocked.Exchange(ref _reached, 1);
			if (_mutation == EnvelopeAdmissionIntegrityMutation.FaultedExecute)
			{
				throw new AdmissionPumpStopFault();
			}
			_release.Task.GetAwaiter().GetResult();
		}
	}

	private sealed class CountingPayloadSerializer(IPayloadSerializer inner, AdmissionCounters counters) : IPayloadSerializer
	{
		public byte[] Serialize<T>(T value) => inner.Serialize(value);
		public byte[] SerializeObject(object value, Type type) => inner.SerializeObject(value, type);
		public byte GetCurrentSerializerId() => inner.GetCurrentSerializerId();
		public string GetCurrentSerializerName() => inner.GetCurrentSerializerName();
		public T Deserialize<T>(byte[] data)
		{
			counters.RecordDeserialization();
			return inner.Deserialize<T>(data);
		}
		public object DeserializeObject(byte[] data, Type type)
		{
			counters.RecordDeserialization();
			return inner.DeserializeObject(data, type);
		}
	}

	private sealed class AdmissionProtector(AdmissionCounters counters) : ITransportPayloadProtector, IDisposable
	{
		public const string Marker = "benchmark-aes256-gcm-v1";
		private readonly AesGcm _aes = new(RandomNumberGenerator.GetBytes(32), 16);

		public byte[] Encrypt(ReadOnlySpan<byte> plaintext)
		{
			var output = new byte[28 + plaintext.Length];
			RandomNumberGenerator.Fill(output.AsSpan(0, 12));
			_aes.Encrypt(output.AsSpan(0, 12), plaintext, output.AsSpan(28), output.AsSpan(12, 16));
			return output;
		}

		public ValueTask<ProtectedTransportPayload> ProtectAsync(ReadOnlyMemory<byte> payload, IMessageContext context,
			CancellationToken cancellationToken) => ProtectSendAsync(payload, null, cancellationToken);

		public ValueTask<ProtectedTransportPayload> ProtectSendAsync(ReadOnlyMemory<byte> payload, string? messageType,
			CancellationToken cancellationToken) => ValueTask.FromResult(new ProtectedTransportPayload(Encrypt(payload.Span), Marker));

		public ValueTask<ReadOnlyMemory<byte>> UnprotectAsync(ReadOnlyMemory<byte> payload, string marker, string? tenantId,
			CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested();
			counters.RecordRestoration();
			Require(marker == Marker && payload.Length >= 28, "Invalid benchmark protection marker or ciphertext.");
			var plaintext = new byte[payload.Length - 28];
			_aes.Decrypt(payload.Span[..12], payload.Span[28..], payload.Span.Slice(12, 16), plaintext);
			return ValueTask.FromResult<ReadOnlyMemory<byte>>(plaintext);
		}

		public void Dispose() => _aes.Dispose();
	}

	private sealed class AdmissionReceiver(AdmissionCounters counters, bool duplicateAfterFinalSettlement) : ITransportReceiver
	{
		private static readonly TransportReceiverCapabilities Capabilities = new()
		{
			HasDeadLetterDestination = true,
			ReportsDeliveryCount = true,
		};
		private TransportReceivedMessage[] _messages = [];
		private int[] _outcomes = [];
		private string?[] _reasons = [];
		private int _next;
		private int _settledCount;
		private int _duplicateSettlements;
		private TaskCompletionSource _gate = NewCompletion();
		private TaskCompletionSource _settled = NewCompletion();
		private long _firstSettlement;

		public string Source => TransportName;
		public Task Settled => _settled.Task;
		public long FirstSettlementTimestamp => Volatile.Read(ref _firstSettlement);
		public int DuplicateSettlements => Volatile.Read(ref _duplicateSettlements);

		public void Reset(TransportReceivedMessage[] messages)
		{
			_messages = messages;
			_outcomes = new int[messages.Length];
			_reasons = new string?[messages.Length];
			_next = 0;
			_settledCount = 0;
			_duplicateSettlements = 0;
			_firstSettlement = 0;
			_gate = NewCompletion();
			_settled = NewCompletion();
		}

		public void Release() => _gate.SetResult();

		public async Task<IReadOnlyList<TransportReceivedMessage>> ReceiveAsync(int maxMessages, CancellationToken cancellationToken)
		{
			await _gate.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
			if (_next == _messages.Length)
			{
				await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
			}
			var count = Math.Min(maxMessages, _messages.Length - _next);
			var batch = new TransportReceivedMessage[count];
			Array.Copy(_messages, _next, batch, 0, count);
			_next += count;
			return batch;
		}

		public Task AcknowledgeAsync(TransportReceivedMessage message, CancellationToken cancellationToken) => Record(message, 1, null);
		public Task RejectAsync(TransportReceivedMessage message, string? reason, bool requeue, CancellationToken cancellationToken) =>
			Record(message, requeue ? 3 : 2, reason);
		public object? GetService(Type serviceType) => serviceType == typeof(TransportReceiverCapabilities) ? Capabilities : null;
		public ValueTask DisposeAsync() => ValueTask.CompletedTask;

		public void VerifyNoDuplicateSettlements() =>
			Require(DuplicateSettlements == 0, "A delivery was settled twice; the receipt is invalid.");

		public void VerifyDeadLetterReasons(string fragment)
		{
			foreach (var reason in _reasons)
			{
				Require(reason?.Contains(fragment, StringComparison.Ordinal) == true,
					$"Wrong dead-letter reason: expected '{fragment}', got '{reason}'.");
			}
		}

		private Task Record(TransportReceivedMessage message, int outcome, string? reason)
		{
			var index = (int)message.ProviderData["benchmark-index"];
			if (Interlocked.CompareExchange(ref _outcomes[index], outcome, 0) != 0)
			{
				_ = Interlocked.Increment(ref _duplicateSettlements);
				_ = _settled.TrySetException(new InvalidOperationException("A delivery was settled twice."));
				return Task.CompletedTask;
			}
			_reasons[index] = reason;
			_ = Interlocked.CompareExchange(ref _firstSettlement, Stopwatch.GetTimestamp(), 0);
			counters.RecordSettlement(outcome);
			if (Interlocked.Increment(ref _settledCount) == _messages.Length)
			{
				_settled.SetResult();
				if (duplicateAfterFinalSettlement)
				{
					// Adversarial control: the completion task is already successful, so TrySetException
					// alone cannot remember this duplicate. The post-drain ledger must reject it.
					_ = Record(message, outcome, reason);
				}
			}
			return Task.CompletedTask;
		}

		private static TaskCompletionSource NewCompletion() => new(TaskCreationOptions.RunContinuationsAsynchronously);
	}
}

internal sealed class AdmissionCounters
{
	private int _restores;
	private int _deserializations;
	private int _handled;
	private int _acknowledgements;
	private int _deadLetters;
	private int _requeues;
	private int _dispatcherFactoryActivations;
	private string?[] _handledPayloads = [];

	public int DispatcherFactoryActivations => Volatile.Read(ref _dispatcherFactoryActivations);
	public void RecordDispatcherActivation() => _ = Interlocked.Increment(ref _dispatcherFactoryActivations);
	public void RecordDeserialization() => _ = Interlocked.Increment(ref _deserializations);
	public void RecordRestoration() => _ = Interlocked.Increment(ref _restores);
	public void PreparePayloadVerification(int messages) => _handledPayloads = new string?[messages];
	public string? GetHandledPayload(int index) => _handledPayloads[index];

	public void RecordSettlement(int outcome) => _ = outcome switch
	{
		1 => Interlocked.Increment(ref _acknowledgements),
		2 => Interlocked.Increment(ref _deadLetters),
		_ => Interlocked.Increment(ref _requeues),
	};

	public void RecordHandledPayload(string data)
	{
		var index = Interlocked.Increment(ref _handled) - 1;
		_handledPayloads[index] = data;
	}

	public EnvelopeAdmissionCounts Snapshot() => new(_restores, _deserializations, _handled,
		_acknowledgements, _deadLetters, _requeues, _dispatcherFactoryActivations);

	public void Reset()
	{
		_restores = _deserializations = _handled = _acknowledgements = _deadLetters = _requeues = _dispatcherFactoryActivations = 0;
		_handledPayloads = [];
	}
}

internal sealed class AdmissionAcceptedHandler(AdmissionCounters counters) : IEventHandler<AdmissionAcceptedEvent>
{
	public ValueTask HandleAsync(AdmissionAcceptedEvent message, IMessageContext context, CancellationToken cancellationToken)
	{
		counters.RecordHandledPayload(message.Data);
		return ValueTask.CompletedTask;
	}
}

internal sealed class AdmissionUnrelatedHandler<TLeft, TRight> : IEventHandler<AdmissionUnrelatedEvent<TLeft, TRight>>, IInvocableHandler
{
	public ValueTask HandleAsync(AdmissionUnrelatedEvent<TLeft, TRight> message, IMessageContext context,
		CancellationToken cancellationToken) => throw new InvalidOperationException("An unrelated handler must never run.");

	public async ValueTask<object?> InvokeAsync(IDispatchMessage message, IMessageContext context, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(message);
		if (message is not AdmissionUnrelatedEvent<TLeft, TRight> supported)
		{
			throw new InvalidOperationException("The unrelated handler does not support this message type.");
		}
		await HandleAsync(supported, context, cancellationToken).ConfigureAwait(false);
		return null;
	}
}
