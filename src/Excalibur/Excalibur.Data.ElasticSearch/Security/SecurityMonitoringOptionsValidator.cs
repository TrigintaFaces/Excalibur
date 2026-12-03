// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text;

using Microsoft.Extensions.Options;

namespace Excalibur.Data.ElasticSearch.Security;

/// <summary>Validates <see cref="SecurityMonitoringOptions"/> at startup. Reflection-free (AOT-safe).</summary>
internal sealed class SecurityMonitoringOptionsValidator : IValidateOptions<SecurityMonitoringOptions>
{
	private const string Indices = nameof(SecurityMonitoringOptions.Indices);

	/// <inheritdoc/>
	public ValidateOptionsResult Validate(string? name, SecurityMonitoringOptions options)
	{
		ArgumentNullException.ThrowIfNull(options);

		var failures = new List<string>();

		// The monitoring loop delays by this value between alert-processing passes: a non-positive interval
		// makes it spin without pause (zero) or throw at the first delay (negative).
		if (options.MonitoringInterval <= TimeSpan.Zero)
		{
			failures.Add(
				$"{nameof(SecurityMonitoringOptions.MonitoringInterval)} must be greater than zero (was {options.MonitoringInterval}).");
		}

		// The threshold is compared as "failed attempts >= threshold": at or below zero the comparison is
		// always true, so every failed sign-in would raise an unauthorized-access threat.
		if (options.FailedLoginThreshold < 1)
		{
			failures.Add(
				$"{nameof(SecurityMonitoringOptions.FailedLoginThreshold)} must be at least 1 (was {options.FailedLoginThreshold}).");
		}

		// Both durations are compared by Elasticsearch, as date math in whole seconds: a claim lease against the
		// instant a claim recorded, the retention period against a sign-in's timestamp.
		RequireWholeSeconds(nameof(SecurityMonitoringOptions.AlertClaimLeaseDuration), options.AlertClaimLeaseDuration, failures);
		RequireWholeSeconds(nameof(SecurityMonitoringOptions.SignInRetentionPeriod), options.SignInRetentionPeriod, failures);

		ValidateIndices(options.Indices, failures);

		return failures.Count > 0 ? ValidateOptionsResult.Fail(failures) : ValidateOptionsResult.Success;
	}

	private static void RequireWholeSeconds(string setting, TimeSpan value, List<string> failures)
	{
		if (value < TimeSpan.FromSeconds(1) || value.Ticks % TimeSpan.TicksPerSecond != 0)
		{
			failures.Add($"{setting} must be a whole number of seconds, at least one (was {value}).");
		}
	}

	// Every request of the monitor names one of these indices, so a name Elasticsearch rejects fails every
	// request of that kind, and two kinds of document sharing one index read each other's documents.
	private static void ValidateIndices(SecurityMonitoringIndexOptions? indices, List<string> failures)
	{
		if (indices is null)
		{
			failures.Add($"{Indices} must not be null.");
			return;
		}

		var before = failures.Count;
		Require(nameof(SecurityMonitoringIndexOptions.Prefix), indices.Prefix, failures);
		RequireIfSet(nameof(SecurityMonitoringIndexOptions.Alerts), indices.Alerts, failures);
		RequireIfSet(nameof(SecurityMonitoringIndexOptions.Threats), indices.Threats, failures);
		RequireIfSet(nameof(SecurityMonitoringIndexOptions.SignIns), indices.SignIns, failures);
		RequireIfSet(nameof(SecurityMonitoringIndexOptions.SecurityEvents), indices.SecurityEvents, failures);
		RequireIfSet(nameof(SecurityMonitoringIndexOptions.MonitoringEvents), indices.MonitoringEvents, failures);
		RequireIfSet(nameof(SecurityMonitoringIndexOptions.ThreatIndicators), indices.ThreatIndicators, failures);
		if (failures.Count != before)
		{
			return;
		}

		(string Setting, string Index)[] resolved =
		[
			(nameof(SecurityMonitoringIndexOptions.Alerts), indices.AlertIndex),
			(nameof(SecurityMonitoringIndexOptions.Threats), indices.ThreatIndex),
			(nameof(SecurityMonitoringIndexOptions.SignIns), indices.SignInIndex),
			(nameof(SecurityMonitoringIndexOptions.SecurityEvents), indices.SecurityEventIndex),
			(nameof(SecurityMonitoringIndexOptions.MonitoringEvents), indices.MonitoringEventIndex),
			(nameof(SecurityMonitoringIndexOptions.ThreatIndicators), indices.ThreatIndicatorIndex),
		];

		// Only a prefix too long to carry its suffix gets here with an unusable name.
		foreach (var (setting, index) in resolved)
		{
			if (!IsIndexName(index))
			{
				failures.Add($"{Indices}: the index name '{index}' derived for {setting} is longer than 255 bytes.");
			}
		}

		foreach (var shared in resolved.GroupBy(static entry => entry.Index, StringComparer.Ordinal).Where(static group => group.Count() > 1))
		{
			failures.Add(
				$"{Indices}: {string.Join(" and ", shared.Select(static entry => entry.Setting))} resolve to the same index '{shared.Key}'. Each kind of document needs an index of its own.");
		}
	}

	private static void RequireIfSet(string setting, string? value, List<string> failures)
	{
		if (value is not null)
		{
			Require(setting, value, failures);
		}
	}

	private static void Require(string setting, string value, List<string> failures)
	{
		if (!IsIndexName(value))
		{
			failures.Add(
				$"{Indices}.{setting} must be a valid Elasticsearch index name: lower case, not empty, at most 255 bytes, "
				+ $"not starting with '-', '_' or '+', and without spaces, commas or any of \\ / * ? \" < > | # : (was '{value}').");
		}
	}

	// The rules Elasticsearch applies when it creates an index.
	private static bool IsIndexName(string value) =>
		value.Length != 0
		&& value is not "." and not ".."
		&& value[0] is not '-' and not '_' and not '+'
		&& Encoding.UTF8.GetByteCount(value) <= 255
		&& !value.Any(static character => char.IsUpper(character) || char.IsWhiteSpace(character) || character is '\\' or '/' or '*' or '?' or '"' or '<' or '>' or '|' or ',' or '#' or ':');
}
