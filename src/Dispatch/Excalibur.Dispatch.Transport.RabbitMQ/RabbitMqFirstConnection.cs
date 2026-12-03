// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Net.Sockets;
using System.Security.Authentication;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using Polly;
using Polly.Retry;

using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

namespace Excalibur.Dispatch.Transport.RabbitMQ;

/// <summary>
/// Opens the first broker connection while the host starts, waiting a bounded time for a broker that is
/// not reachable yet. A connection that was established once is recovered by the client itself.
/// </summary>
internal static partial class RabbitMqFirstConnection
{
	private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(30);

	internal static async Task<IConnection> OpenAsync(
		IServiceProvider provider, IConnectionFactory factory, string transportName)
	{
		var options = provider.GetRequiredService<IOptionsMonitor<RabbitMQConnectRetryOptions>>().Get(transportName);
		var pipeline = new ResiliencePipelineBuilder { TimeProvider = provider.GetService<TimeProvider>() };
		if (options.MaxRetryCount > 0)
		{
			var logger = provider.GetService<ILoggerFactory>()?.CreateLogger(typeof(RabbitMqFirstConnection).FullName!)
				?? NullLogger.Instance;
			_ = pipeline.AddRetry(new RetryStrategyOptions
			{
				ShouldHandle = static args => new ValueTask<bool>(IsBrokerUnreachable(args.Outcome.Exception)),
				BackoffType = DelayBackoffType.Exponential,
				MaxRetryAttempts = options.MaxRetryCount,
				Delay = options.Delay,
				MaxDelay = MaxWait,
				OnRetry = args =>
				{
					LogRetry(logger, args.AttemptNumber + 1, options.MaxRetryCount, args.RetryDelay, args.Outcome.Exception);
					return default;
				},
			});
		}

		// A stopping host must not sit in a wait. Outside a host there is no such signal.
		var stopping = provider.GetService<IHostApplicationLifetime>()?.ApplicationStopping ?? CancellationToken.None;
		return await pipeline.Build().ExecuteAsync(
			static async (connectionFactory, cancellationToken) =>
				await connectionFactory.CreateConnectionAsync(cancellationToken).ConfigureAwait(false),
			factory,
			stopping).ConfigureAwait(false);
	}

	// The client wraps every connect failure in BrokerUnreachableException, including a rejected login and
	// a failed TLS handshake. Those do not heal by waiting, so they are told apart by their cause.
	private static bool IsBrokerUnreachable(Exception? failure) =>
		failure is SocketException ||
		(failure is BrokerUnreachableException && !HasCause<AuthenticationFailureException>(failure)
			&& !HasCause<AuthenticationException>(failure));

	private static bool HasCause<TCause>(Exception? failure)
		where TCause : Exception =>
		failure switch
		{
			null => false,
			TCause => true,
			AggregateException aggregate => aggregate.InnerExceptions.Any(HasCause<TCause>),
			_ => HasCause<TCause>(failure.InnerException),
		};

	[LoggerMessage(RabbitMqEventId.FirstConnectionRetry, LogLevel.Warning,
		"RabbitMQ broker is not reachable; retry {Attempt} of {MaxRetries} in {Delay}.")]
	private static partial void LogRetry(ILogger logger, int attempt, int maxRetries, TimeSpan delay, Exception? exception);
}
