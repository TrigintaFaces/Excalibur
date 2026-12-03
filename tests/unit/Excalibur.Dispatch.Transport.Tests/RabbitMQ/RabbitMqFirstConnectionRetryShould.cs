// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Net.Sockets;

using Excalibur.Dispatch.Transport.RabbitMQ;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

namespace Excalibur.Dispatch.Transport.Tests.RabbitMQ;

/// <summary>
/// The transport opens its first broker connection while the host starts. These arms bind that a broker
/// which is not reachable yet is waited for, within a bounded and configurable budget, and that nothing
/// other than an unreachable broker is retried. Every arm runs on the real container with a
/// consumer-supplied connection factory; time is the container's <see cref="TimeProvider"/>, so no arm sleeps.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Transport")]
public sealed class RabbitMqFirstConnectionRetryShould
{
	private static readonly TimeSpan[] NoWaits = [];

	[Fact]
	public async Task ConnectOnceTheBrokerBecomesReachableWithinTheRetryBudget()
	{
		var factory = new CountingFactory(attempt => attempt switch
		{
			1 => new SocketException((int)SocketError.ConnectionRefused),
			2 or 3 => new BrokerUnreachableException(new SocketException((int)SocketError.ConnectionRefused)),
			_ => null,
		});
		var time = new ImmediateTimeProvider();
		await using var provider = Provider(factory, time, rmq => rmq.ConnectRetry(3, TimeSpan.FromSeconds(1)));

		provider.GetRequiredKeyedService<NamedRabbitMqChannel>("orders").ShouldNotBeNull();

		factory.Attempts.ShouldBe(4);
		time.Waits.ShouldBe([TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4)]);
	}

	[Fact]
	public async Task GiveUpWithTheBrokerFailureOnceTheRetryBudgetIsSpent()
	{
		var unreachable = new BrokerUnreachableException(new SocketException((int)SocketError.ConnectionRefused));
		var factory = new CountingFactory(_ => unreachable);
		var time = new ImmediateTimeProvider();
		await using var provider = Provider(factory, time, rmq => rmq.ConnectRetry(2, TimeSpan.FromMilliseconds(250)));

		Should.Throw<BrokerUnreachableException>(() => provider.GetRequiredKeyedService<NamedRabbitMqChannel>("orders"))
			.ShouldBeSameAs(unreachable);

		factory.Attempts.ShouldBe(3);
		time.Waits.ShouldBe([TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(500)]);
	}

	[Fact]
	public async Task RetryFiveTimesFromOneSecondByDefault()
	{
		var factory = new CountingFactory(_ => new SocketException((int)SocketError.ConnectionRefused));
		var time = new ImmediateTimeProvider();
		await using var provider = Provider(factory, time, static _ => { });

		_ = Should.Throw<SocketException>(() => provider.GetRequiredKeyedService<NamedRabbitMqChannel>("orders"));

		factory.Attempts.ShouldBe(6);
		time.Waits.ShouldBe([
			TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(16)]);
	}

	[Fact]
	public async Task CapEachWaitAtThirtySeconds()
	{
		var factory = new CountingFactory(_ => new SocketException((int)SocketError.ConnectionRefused));
		var time = new ImmediateTimeProvider();
		await using var provider = Provider(factory, time, rmq => rmq.ConnectRetry(3, TimeSpan.FromSeconds(20)));

		_ = Should.Throw<SocketException>(() => provider.GetRequiredKeyedService<NamedRabbitMqChannel>("orders"));

		time.Waits.ShouldBe([TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30)]);
	}

	[Fact]
	public async Task MakeASingleAttemptWhenRetryIsSetToZero()
	{
		var factory = new CountingFactory(_ => new SocketException((int)SocketError.ConnectionRefused));
		var time = new ImmediateTimeProvider();
		await using var provider = Provider(factory, time, rmq => rmq.ConnectRetry(0));

		_ = Should.Throw<SocketException>(() => provider.GetRequiredKeyedService<NamedRabbitMqChannel>("orders"));

		factory.Attempts.ShouldBe(1);
		time.Waits.ShouldBe(NoWaits);
	}

	// LIVENESS: every arm above is satisfied by a transport that can never connect.
	[Fact]
	public async Task ConnectOnceWithoutWaitingWhenTheBrokerIsReachable()
	{
		var factory = new CountingFactory(_ => null);
		var time = new ImmediateTimeProvider();
		await using var provider = Provider(factory, time, static _ => { });

		provider.GetRequiredKeyedService<NamedRabbitMqChannel>("orders").ShouldNotBeNull();

		factory.Attempts.ShouldBe(1);
		time.Waits.ShouldBe(NoWaits);
	}

	[Theory]
	[InlineData("authentication")]
	[InlineData("tls")]
	[InlineData("other")]
	public async Task FailOnTheFirstAttemptWhenTheFailureIsNotAnUnreachableBroker(string kind)
	{
		Exception failure = kind switch
		{
			// The client reports a refused login and a failed TLS handshake wrapped in its "unreachable" type.
			"authentication" => new BrokerUnreachableException(new AuthenticationFailureException("ACCESS_REFUSED")),
			"tls" => new BrokerUnreachableException(new System.Security.Authentication.AuthenticationException("handshake")),
			_ => new InvalidOperationException("misconfigured"),
		};
		var factory = new CountingFactory(_ => failure);
		var time = new ImmediateTimeProvider();
		await using var provider = Provider(factory, time, static _ => { });

		Should.Throw<Exception>(() => provider.GetRequiredKeyedService<NamedRabbitMqChannel>("orders"))
			.ShouldBeSameAs(failure);

		factory.Attempts.ShouldBe(1);
		time.Waits.ShouldBe(NoWaits);
	}

	[Fact]
	public void RefuseTheDefaultAccountOnceWithoutWaiting()
	{
		var time = new ImmediateTimeProvider();
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddSingleton<TimeProvider>(time);
		_ = services.AddRabbitMQTransport("orders", rmq => rmq
			.HostName("broker.internal").Port(5671).UseSsl().Credentials("guest", "guest")); // pragma: allowlist secret
		using var provider = services.BuildServiceProvider();

		_ = Should.Throw<TransportSecurityException>(() => provider.GetRequiredKeyedService<NamedRabbitMqChannel>("orders"));

		time.Waits.ShouldBe(NoWaits);
	}

	[Fact]
	public async Task RetryTheUnnamedConnectionRegistrationToo()
	{
		var factory = new CountingFactory(attempt => attempt <= 2 ? new SocketException((int)SocketError.ConnectionRefused) : null);
		var time = new ImmediateTimeProvider();
		await using var provider = Provider(factory, time, static _ => { });

		provider.GetRequiredService<IConnection>().ShouldNotBeNull();

		factory.Attempts.ShouldBe(3);
	}

	[Fact]
	public async Task StopWaitingWhenTheHostIsStopping()
	{
		using var stopping = new CancellationTokenSource();
		var lifetime = A.Fake<IHostApplicationLifetime>();
		_ = A.CallTo(() => lifetime.ApplicationStopping).Returns(stopping.Token);
		var factory = new CountingFactory(_ => new SocketException((int)SocketError.ConnectionRefused));

		// The host is told to stop as the transport begins its first wait. A transport that ignores the
		// signal waits the wait out and goes on to spend its whole retry budget.
		var time = new ImmediateTimeProvider { OnWait = stopping.Cancel };
		await using var provider = Provider(factory, time, static _ => { }, lifetime);

		_ = Should.Throw<OperationCanceledException>(() => provider.GetRequiredKeyedService<NamedRabbitMqChannel>("orders"));

		factory.Attempts.ShouldBe(1);
	}

	[Theory]
	[InlineData(-1, 1000)]
	[InlineData(5, 0)]
	[InlineData(5, -1)]
	public async Task RefuseRetrySettingsThatCannotBeHonoured(int count, int delayMilliseconds)
	{
		var factory = new CountingFactory(_ => null);
		await using var provider = Provider(factory, new ImmediateTimeProvider(), static _ => { },
			configureServices: services => services.Configure<RabbitMQConnectRetryOptions>("orders", options =>
			{
				options.MaxRetryCount = count;
				options.Delay = TimeSpan.FromMilliseconds(delayMilliseconds);
			}));

		var error = Should.Throw<OptionsValidationException>(() => provider.GetRequiredKeyedService<NamedRabbitMqChannel>("orders"));

		error.OptionsType.ShouldBe(typeof(RabbitMQConnectRetryOptions));
		factory.Attempts.ShouldBe(0);
	}

	[Fact]
	public async Task HonourSettingsSuppliedThroughTheNamedOptions()
	{
		var factory = new CountingFactory(_ => new SocketException((int)SocketError.ConnectionRefused));
		var time = new ImmediateTimeProvider();
		await using var provider = Provider(factory, time, static _ => { },
			configureServices: services => services.Configure<RabbitMQConnectRetryOptions>("orders", options =>
			{
				options.MaxRetryCount = 1;
				options.Delay = TimeSpan.FromSeconds(3);
			}));

		_ = Should.Throw<SocketException>(() => provider.GetRequiredKeyedService<NamedRabbitMqChannel>("orders"));

		factory.Attempts.ShouldBe(2);
		time.Waits.ShouldBe([TimeSpan.FromSeconds(3)]);
	}

	[Fact]
	public void RefuseOutOfRangeBuilderArguments()
	{
		var services = new ServiceCollection();

		_ = Should.Throw<ArgumentOutOfRangeException>(() => services.AddRabbitMQTransport("a", rmq => rmq.ConnectRetry(-1)));
		_ = Should.Throw<ArgumentOutOfRangeException>(() => services.AddRabbitMQTransport("b", rmq => rmq.ConnectRetry(1, TimeSpan.Zero)));
	}

	private static ServiceProvider Provider(
		IConnectionFactory factory,
		TimeProvider time,
		Action<IRabbitMQTransportBuilder> configure,
		IHostApplicationLifetime? lifetime = null,
		Action<IServiceCollection>? configureServices = null)
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddSingleton(time);
		_ = services.AddSingleton(factory);
		if (lifetime is not null)
		{
			_ = services.AddSingleton(lifetime);
		}

		_ = services.AddRabbitMQTransport("orders", rmq =>
		{
			_ = rmq.ConnectionString("amqps://app:secret@broker.internal:5671/"); // pragma: allowlist secret
			configure(rmq);
		});
		configureServices?.Invoke(services);
		return services.BuildServiceProvider();
	}

	/// <summary>A consumer-supplied factory that fails as told, per attempt, and counts the attempts.</summary>
	private sealed class CountingFactory : IConnectionFactory
	{
		private readonly IConnectionFactory _unused = A.Fake<IConnectionFactory>();
		private readonly Func<int, Exception?> _failure;
		private int _attempts;

		public CountingFactory(Func<int, Exception?> failure) => _failure = failure;

		public int Attempts => Volatile.Read(ref _attempts);

		public IDictionary<string, object?> ClientProperties { get => _unused.ClientProperties; set => _unused.ClientProperties = value; }
		public string Password { get => _unused.Password; set => _unused.Password = value; }
		public ushort RequestedChannelMax { get => _unused.RequestedChannelMax; set => _unused.RequestedChannelMax = value; }
		public uint RequestedFrameMax { get => _unused.RequestedFrameMax; set => _unused.RequestedFrameMax = value; }
		public TimeSpan RequestedHeartbeat { get => _unused.RequestedHeartbeat; set => _unused.RequestedHeartbeat = value; }
		public string UserName { get => _unused.UserName; set => _unused.UserName = value; }
		public string VirtualHost { get => _unused.VirtualHost; set => _unused.VirtualHost = value; }
		public ICredentialsProvider? CredentialsProvider { get => _unused.CredentialsProvider; set => _unused.CredentialsProvider = value; }
		public Uri Uri { get => _unused.Uri; set => _unused.Uri = value; }
		public string? ClientProvidedName { get => _unused.ClientProvidedName; set => _unused.ClientProvidedName = value; }
		public TimeSpan HandshakeContinuationTimeout { get => _unused.HandshakeContinuationTimeout; set => _unused.HandshakeContinuationTimeout = value; }
		public TimeSpan ContinuationTimeout { get => _unused.ContinuationTimeout; set => _unused.ContinuationTimeout = value; }
		public ushort ConsumerDispatchConcurrency { get => _unused.ConsumerDispatchConcurrency; set => _unused.ConsumerDispatchConcurrency = value; }

		public IAuthMechanismFactory AuthMechanismFactory(IEnumerable<string> mechanismNames) => _unused.AuthMechanismFactory(mechanismNames)!;

		public Task<IConnection> CreateConnectionAsync(CancellationToken cancellationToken = default)
		{
			var failure = _failure(Interlocked.Increment(ref _attempts));
			return failure is null ? Task.FromResult(A.Fake<IConnection>()) : Task.FromException<IConnection>(failure);
		}

		public Task<IConnection> CreateConnectionAsync(string clientProvidedName, CancellationToken cancellationToken = default) =>
			CreateConnectionAsync(cancellationToken);

		public Task<IConnection> CreateConnectionAsync(IEnumerable<string> hostnames, CancellationToken cancellationToken = default) =>
			CreateConnectionAsync(cancellationToken);

		public Task<IConnection> CreateConnectionAsync(IEnumerable<string> hostnames, string clientProvidedName, CancellationToken cancellationToken = default) =>
			CreateConnectionAsync(cancellationToken);

		public Task<IConnection> CreateConnectionAsync(IEnumerable<AmqpTcpEndpoint> endpoints, CancellationToken cancellationToken = default) =>
			CreateConnectionAsync(cancellationToken);

		public Task<IConnection> CreateConnectionAsync(IEnumerable<AmqpTcpEndpoint> endpoints, string clientProvidedName, CancellationToken cancellationToken = default) =>
			CreateConnectionAsync(cancellationToken);
	}

	/// <summary>Records each requested wait and elapses it at once, so a retry schedule is observed without sleeping.</summary>
	private sealed class ImmediateTimeProvider : TimeProvider
	{
		private readonly List<TimeSpan> _waits = [];

		/// <summary>Runs when a wait begins, before it elapses.</summary>
		public Action? OnWait { get; init; }

		public TimeSpan[] Waits
		{
			get
			{
				lock (_waits)
				{
					return [.. _waits];
				}
			}
		}

		public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
		{
			lock (_waits)
			{
				_waits.Add(dueTime);
			}

			OnWait?.Invoke();
			_ = ThreadPool.QueueUserWorkItem(_ => callback(state));
			return new NoTimer();
		}

		private sealed class NoTimer : ITimer
		{
			public bool Change(TimeSpan dueTime, TimeSpan period) => true;

			public void Dispose()
			{
			}

			public ValueTask DisposeAsync() => ValueTask.CompletedTask;
		}
	}
}
