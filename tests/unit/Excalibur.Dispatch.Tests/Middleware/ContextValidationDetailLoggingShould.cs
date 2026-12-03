// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

#pragma warning disable CA2012 // FakeItEasy .Returns() stores ValueTask

using Excalibur.Dispatch;
using Excalibur.Dispatch.Options.Validation;
using Excalibur.Dispatch.Validation;
using Excalibur.Dispatch.Validation.Context;

using Microsoft.Extensions.Logging;

using Tests.Shared.TestDoubles;

namespace Excalibur.Dispatch.Tests.Middleware;

/// <summary>
/// <see cref="ContextValidationOptions.EnableDetailedDiagnostics"/> decides whether the details of a
/// validation failure, which can carry field values, reach the log.
/// </summary>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Middleware)]
public sealed class ContextValidationDetailLoggingShould
{
	private const string DetailKey = "TraceParent_Invalid";
	private const string DetailValue = "not-a-trace-parent";

	[Fact]
	public async Task LogEachFailureDetailWhenDetailedDiagnosticsAreOn()
	{
		var log = await RunFailingValidationAsync(enableDetailedDiagnostics: true);

		log.ShouldContain(entry => entry.Contains(DetailKey, StringComparison.Ordinal) && entry.Contains(DetailValue, StringComparison.Ordinal));
	}

	[Fact]
	public async Task KeepFailureDetailsOutOfTheLogWhenDetailedDiagnosticsAreOff()
	{
		var log = await RunFailingValidationAsync(enableDetailedDiagnostics: false);

		// The failure itself is still reported; only the detail, and the value in it, is withheld.
		log.ShouldContain(entry => entry.Contains("Context validation failed", StringComparison.Ordinal));
		log.ShouldNotContain(entry => entry.Contains(DetailValue, StringComparison.Ordinal));
	}

	private static async Task<List<string>> RunFailingValidationAsync(bool enableDetailedDiagnostics)
	{
		var validator = A.Fake<IContextValidator>();
		A.CallTo(() => validator.ValidateAsync(A<IDispatchMessage>._, A<IMessageContext>._, A<CancellationToken>._))
			.Returns(new ValueTask<ContextValidationResult>(ContextValidationResult.FailureWithDetails(
				"Corrupted fields detected",
				missingFields: null,
				corruptedFields: ["TraceParent"],
				new Dictionary<string, object?>(StringComparer.Ordinal) { [DetailKey] = DetailValue },
				ValidationSeverity.Error)));
		var logger = new RecordingLogger();
		var middleware = new ContextValidationMiddleware(
			validator,
			logger,
			Microsoft.Extensions.Options.Options.Create(new ContextValidationOptions
			{
				Mode = ValidationMode.Strict,
				EnableDetailedDiagnostics = enableDetailedDiagnostics,
			}),
			null);
		var context = new TestMessageContext { MessageId = Guid.NewGuid().ToString(), MessageType = "TestMessage" };

		_ = await middleware.InvokeAsync(
			A.Fake<IDispatchMessage>(),
			context,
			static (_, _, _) => new ValueTask<IMessageResult>(MessageResult.Success()),
			CancellationToken.None);

		return logger.Entries;
	}

	private sealed class RecordingLogger : ILogger<ContextValidationMiddleware>
	{
		public List<string> Entries { get; } = [];

		public IDisposable? BeginScope<TState>(TState state)
			where TState : notnull => null;

		public bool IsEnabled(LogLevel logLevel) => true;

		public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
			=> Entries.Add(formatter(state, exception));
	}
}
