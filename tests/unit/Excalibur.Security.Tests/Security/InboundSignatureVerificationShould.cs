// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.Json.Serialization;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Transport;
using Excalibur.Security;

using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Tests.Security;

/// <summary>
/// End-to-end lock: a message RECEIVED through a transport is verified, whatever the sender put on it.
/// </summary>
/// <remarks>
/// Everything resolves from a real <see cref="ServiceProvider"/> built through <c>AddMessageSigning</c> and
/// <c>AddDispatch</c>, and the inbound message enters through a real transport adapter's receive path, so
/// the arm observes the direction the pipeline actually establishes, not one a test wrote into a context.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Security")]
public sealed class InboundSignatureVerificationShould
{
	/// <summary>
	/// SAFETY. An unsigned message received through a transport must not reach its handler when signatures
	/// are required. Before the fix, direction came only from an Items entry no receive path writes, so a
	/// received message was treated as outgoing, ran its handler, and was then "signed".
	/// </summary>
	[Fact]
	public async Task RefuseAnUnsignedMessageReceivedThroughATransport()
	{
		using var provider = BuildProvider(out var handler);
		var dispatcher = provider.GetRequiredService<IDispatcher>();
		await using var adapter = new InMemoryTransportAdapter(NullLogger<InMemoryTransportAdapter>.Instance);
		await adapter.StartAsync(CancellationToken.None);

		var result = await adapter.ReceiveAsync(new SignedProbe { Value = "x" }, dispatcher, CancellationToken.None);

		handler.Calls.ShouldBe(0, "an unsigned inbound message must never reach its handler");
		result.Succeeded.ShouldBeFalse();
	}

	/// <summary>
	/// LIVENESS partner. A local dispatch of the same message is not a received message: nothing crossed a
	/// process boundary, so there is nothing to verify and the handler runs.
	/// </summary>
	[Fact]
	public async Task RunTheHandlerForALocalDispatch()
	{
		using var provider = BuildProvider(out var handler);
		var dispatcher = provider.GetRequiredService<IDispatcher>();

		var result = await dispatcher.DispatchAsync(new SignedProbe { Value = "x" }, CancellationToken.None);

		result.Succeeded.ShouldBeTrue(result.ErrorMessage);
		handler.Calls.ShouldBe(1);
	}

	private static ServiceProvider BuildProvider(out ProbeHandler handler)
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		var keyProvider = A.Fake<IKeyProvider>();
		_ = A.CallTo(() => keyProvider.GetKeyAsync(A<string>._, A<CancellationToken>._))
			.Returns(Task.FromResult(new byte[32]));
		_ = services.AddSingleton(keyProvider);
		_ = services.AddMessageSigning(static o => o.DefaultKeyId = "k1");

		handler = new ProbeHandler();
		_ = services.AddSingleton<IActionHandler<SignedProbe>>(handler);
		_ = services.AddSingleton(handler);
		_ = services.AddActionHandler<SignedProbe, ProbeHandler>(ServiceLifetime.Singleton);
		_ = services.AddDispatch();

		return services.BuildServiceProvider();
	}

	internal sealed class SignedProbe : IDispatchAction
	{
		[JsonPropertyName("value")]
		public string? Value { get; set; }
	}

	internal sealed class ProbeHandler : IActionHandler<SignedProbe>
	{
		private int _calls;

		public int Calls => _calls;

		public ValueTask HandleAsync(SignedProbe action, IMessageContext context, CancellationToken cancellationToken)
		{
			_ = Interlocked.Increment(ref _calls);
			return ValueTask.CompletedTask;
		}
	}
}
