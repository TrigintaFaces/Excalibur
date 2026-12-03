// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

using Elastic.Clients.Elasticsearch;
using Elastic.Transport;

using Excalibur.Data.ElasticSearch.Internal;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Excalibur.Data.ElasticSearch.Security;

/// <summary>
/// Default implementation of the Elasticsearch security monitor.
/// </summary>
/// <remarks>
/// Every document this monitor stores or reads lives in the index <see cref="SecurityMonitoringOptions.Indices"/>
/// names for that kind of document, and every request names that index. The client supplies the connection only:
/// its default index and its per-type index mappings are not consulted.
/// </remarks>
internal sealed class SecurityMonitor : IElasticsearchSecurityMonitor, ISecuritySignInRetention
{
	/// <summary>A claim this monitor holds on one alert: the alert's identifier and the version the claim wrote.</summary>
	internal readonly record struct AlertClaim(string AlertDocumentId, long SeqNo, long PrimaryTerm);

	/// <summary>The <see cref="DetectedThreat.Source"/> of a threat this monitor detected itself.</summary>
	internal const string DetectionSource = "ElasticsearchSecurityMonitor";

	/// <summary>The number of documents one page of a paged read asks for.</summary>
	internal const int PageSize = 100;

	/// <summary>The most security events one risk calculation reads.</summary>
	internal const int RiskEventLimit = 1000;

	/// <summary>The most expired sign-ins one retention pass deletes; the next pass deletes the next ones.</summary>
	internal const int SignInDeleteLimit = 10000;

	private const int AlertStoreBatchSize = 500;

	// The fields a search filters or sorts on must be exact-match fields; a dynamically mapped string is analyzed text.
	private static readonly byte[] ThreatMappings =
		"""{"properties":{"threatId":{"type":"keyword"},"threatType":{"type":"keyword"},"source":{"type":"keyword"},"detectedAt":{"type":"date"}}}"""u8.ToArray();

	private static readonly byte[] AlertMappings =
		"""{"properties":{"alertId":{"type":"keyword"},"status":{"type":"keyword"},"detectedAt":{"type":"date"},"claimedBy":{"type":"keyword"},"claimedAt":{"type":"date"}}}"""u8.ToArray();

	private static readonly byte[] SignInMappings =
		"""{"properties":{"eventId":{"type":"keyword"},"userId":{"type":"keyword"},"success":{"type":"boolean"},"timestamp":{"type":"date"}}}"""u8.ToArray();

	private static readonly byte[] MarkProcessed =
		"""{"doc":{"status":"Processed"}}"""u8.ToArray();

	// The claim instant is the clock of the node that accepts the write, the same clock the lease is compared on,
	// written in the format this package writes every other instant in.
	private const string ClaimScript =
		"ctx._source.status = 'Claimed'; ctx._source.claimedBy = params.claimant; "
		+ "ctx._source.claimedAt = Instant.ofEpochMilli(ctx._now).atOffset(ZoneOffset.UTC).format(DateTimeFormatter.ofPattern(\"yyyy-MM-dd'T'HH:mm:ss.SSSxxx\"));";

	private readonly ElasticsearchClient _elasticClient;
	private readonly ILogger<SecurityMonitor> _logger;
	private readonly SecurityMonitoringIndexOptions _indices;
	private readonly ConcurrentDictionary<string, bool> _preparedIndices = new(StringComparer.Ordinal);

	// Names this monitor instance in the claims it writes. It identifies the claimant to a reader of the alert;
	// what a completion is checked against is the document version the claim wrote, not this name.
	private readonly string _claimant = $"{Environment.MachineName}/{Guid.NewGuid():N}";
	private readonly long _leaseSeconds;
	private readonly long _signInRetentionSeconds;

	/// <summary>
	/// Initializes a new instance of the <see cref="SecurityMonitor" /> class.
	/// </summary>
	/// <param name="options"> The security monitoring options. </param>
	/// <param name="elasticClient"> The Elasticsearch client. </param>
	/// <param name="logger"> The logger instance. </param>
	/// <exception cref="ArgumentNullException"> Thrown when any parameter is null. </exception>
	public SecurityMonitor(
		IOptions<SecurityMonitoringOptions> options,
		ElasticsearchClient elasticClient,
		ILogger<SecurityMonitor> logger)
	{
		ArgumentNullException.ThrowIfNull(options);

		Configuration = options.Value;
		_indices = Configuration.Indices ?? throw new ArgumentException("The monitoring index names are not set.", nameof(options));
		_elasticClient = elasticClient ?? throw new ArgumentNullException(nameof(elasticClient));
		_logger = logger ?? throw new ArgumentNullException(nameof(logger));
		_leaseSeconds = Math.Max(1, (long)Configuration.AlertClaimLeaseDuration.TotalSeconds);
		_signInRetentionSeconds = Math.Max(1, (long)Configuration.SignInRetentionPeriod.TotalSeconds);

		// Only what this monitor can actually raise. The failed-login threshold is the one detection it
		// performs; anything else reaching a stored alert came from a caller, not from detection here.
		SupportedThreatTypes = new List<ThreatType> { ThreatType.UnauthorizedAccess }.AsReadOnly();
	}

	/// <summary>
	/// Occurs when a threat is detected.
	/// </summary>
	public event EventHandler<ThreatDetectedEventArgs>? ThreatDetected;

	/// <summary>
	/// Occurs when an anomaly is detected.
	/// </summary>
	public event EventHandler<AnomalyDetectedEventArgs>? AnomalyDetected;

	/// <summary>
	/// Occurs when a security alert is generated.
	/// </summary>
	public event EventHandler<SecurityAlertGeneratedEventArgs>? SecurityAlertGenerated;

	/// <summary>
	/// Occurs when an automated response is triggered.
	/// </summary>
	public event EventHandler<AutomatedResponseTriggeredEventArgs>? AutomatedResponseTriggered;

	/// <summary>
	/// Gets the configuration settings for security monitoring.
	/// </summary>
	/// <value> The current security monitoring configuration. </value>
	public SecurityMonitoringOptions Configuration { get; }

	/// <summary>
	/// Gets the collection of threat types that this monitor can detect.
	/// </summary>
	/// <value> A read-only collection of supported threat types. </value>
	public IReadOnlyCollection<ThreatType> SupportedThreatTypes { get; }

	/// <summary>
	/// Gets a value indicating whether automated response is enabled.
	/// </summary>
	/// <value> <c> true </c> if automated response is enabled; otherwise, <c> false </c>. </value>
	public bool AutomatedResponseEnabled => Configuration.AutomatedResponseEnabled;

	/// <summary>
	/// Monitors a security event for compliance and threat detection.
	/// </summary>
	/// <param name="securityEvent"> The security event to monitor. </param>
	/// <param name="cancellationToken"> The cancellation token to monitor for cancellation requests. </param>
	/// <returns> A task representing the asynchronous monitoring operation. </returns>
	public async Task MonitorSecurityEventAsync(SecurityMonitoringEvent securityEvent, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(securityEvent);

		_logger.LogDebug("Monitoring security event: {EventType}", securityEvent.EventType);

		try
		{
			// Index the security event for monitoring. It is serialized here with generated metadata: handed to
			// the client's source serializer it is stored as an empty object on a trimmed host. A write
			// Elasticsearch did not accept is an error, not a monitored event.
			var response = await FrameworkDocumentTransport
				.WriteAsync(
					_elasticClient,
					_indices.MonitoringEventIndex,
					id: null,
					securityEvent,
					FrameworkDocumentJson.For<SecurityMonitoringEvent>(),
					query: null,
					configuration: null,
					cancellationToken)
				.ConfigureAwait(false);
			if (!response.Success)
			{
				throw new InvalidOperationException($"The security monitoring event was not stored: {response.DebugInformation}");
			}

			_logger.LogInformation("Successfully monitored security event {EventId}", securityEvent.EventType);
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "Failed to monitor security event {EventId}", securityEvent.EventType);
			throw;
		}
	}

	/// <summary>
	/// Processes pending security alerts and triggers appropriate automated responses.
	/// </summary>
	/// <param name="cancellationToken"> The cancellation token. </param>
	/// <returns> A task that represents the asynchronous operation. The task result contains the number of alerts this call processed. </returns>
	/// <remarks>
	/// <para>
	/// Reads, oldest first, every alert in the alert index that is pending, and every alert that was claimed longer
	/// ago than <see cref="SecurityMonitoringOptions.AlertClaimLeaseDuration"/> and never completed. Each one goes
	/// through three steps. It is claimed: a write, conditional on the alert not having changed since it was read,
	/// that marks it claimed and records this monitor and the instant. Only the caller whose claim is accepted goes
	/// on. Its response runs. Then its completion is recorded: a second write, conditional on the alert not having
	/// changed since the claim, that marks it processed.
	/// </para>
	/// <para>
	/// The result is at-least-once processing. An alert is never lost: a host that stops after claiming leaves the
	/// alert claimed, and once the lease has run out a later pass claims and processes it. An alert is not
	/// processed by two hosts while a lease runs. A response can run more than once: after such a stop, or when a
	/// response outlasts the lease. Responders must be idempotent. A response that throws is not recorded as
	/// done; the alert stays claimed and is processed again after the lease.
	/// </para>
	/// <para>
	/// The lease is measured by Elasticsearch's clock on both sides, the instant the claim records and the
	/// comparison the read makes, so the hosts' own clocks play no part. The count returned is the number of
	/// alerts whose completion this call recorded. An alert index that does not exist yet holds no alerts.
	/// </para>
	/// </remarks>
	/// <exception cref="InvalidOperationException"> Thrown when Elasticsearch did not answer the read of claimable alerts, or refused a claim or a completion for a reason other than the alert having changed. </exception>
	public async Task<int> ProcessSecurityAlertsAsync(CancellationToken cancellationToken)
	{
		_logger.LogInformation("Starting security alert processing");
		var alertsProcessed = 0;

		try
		{
			await foreach (var page in ReadClaimableAlertsAsync(cancellationToken).ConfigureAwait(false))
			{
				foreach (var hit in page)
				{
					// Claim, respond, complete. A claim another caller won, a response that threw and a
					// completion that was refused each leave the alert to a later pass or to its new claimant.
					if (await TryClaimAlertAsync(hit, cancellationToken).ConfigureAwait(false) is { } claim
						&& ProcessSecurityAlert(hit.Source)
						&& await TryCompleteAlertAsync(claim, cancellationToken).ConfigureAwait(false))
					{
						alertsProcessed++;
					}
				}
			}

			_logger.LogInformation("Processed {AlertsProcessed} security alerts", alertsProcessed);
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "Failed to process security alerts");
			throw;
		}

		return alertsProcessed;
	}

	/// <summary>
	/// Calculates the current security risk score based on recent events and system state.
	/// </summary>
	/// <param name="riskCalculationRequest"> The risk calculation request with parameters. </param>
	/// <param name="cancellationToken"> The cancellation token to monitor for cancellation requests. </param>
	/// <returns>
	/// A task that represents the asynchronous operation. The task result contains the calculated risk score and contributing factors.
	/// </returns>
	/// <remarks>
	/// Reads at most 1000 events of the last 24 hours from the security event index, and no other index. When more
	/// than 1000 match, the risk is calculated from 1000 of them, in no defined order, and a warning is logged
	/// saying that the read was cut; the result itself does not say so. This package stores nothing in that index:
	/// the application stores its <see cref="ElasticsearchSecurityEvent"/> documents there, with <c>timestamp</c>
	/// mapped as a date. An index that does not exist yet is read as no events.
	/// </remarks>
	/// <exception cref="InvalidOperationException"> Thrown when Elasticsearch did not answer the search; a failed read is never reported as low risk. </exception>
	public async Task<SecurityRiskScore> CalculateSecurityRiskAsync(
		RiskCalculationRequest riskCalculationRequest,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(riskCalculationRequest);

		_logger.LogDebug("Calculating security risk for time window: {TimeWindow}", riskCalculationRequest.TimeWindow);

		try
		{
			SecurityRiskScore riskScore;

			// Query recent security events from the security event index
			var events = await SearchAsync<ElasticsearchSecurityEvent>(
					_indices.SecurityEventIndex,
					"stored security events",
					static writer =>
					{
						// One more than is used, so that a read that was cut is known to have been cut.
						writer.WriteNumber("size", RiskEventLimit + 1);
						writer.WritePropertyName("query");
						FrameworkDocumentTransport.WriteRangeClause(writer, "timestamp", "now-24h", lte: null);
					},
					cancellationToken)
				.ConfigureAwait(false);

			if (events.Returned > RiskEventLimit)
			{
				_logger.LogWarning(
					"The security risk was calculated from {Limit} security events of the last 24 hours, and more than {Limit} match: the events beyond the limit were not read",
					RiskEventLimit,
					RiskEventLimit);
			}

			if (events.Hits.Count != 0)
			{
				var riskLevel = await CalculateSecurityRiskAsync(events.Hits.Take(RiskEventLimit).Select(static hit => hit.Source), null, cancellationToken)
					.ConfigureAwait(false);
				riskScore = new SecurityRiskScore(riskLevel, CalculateNumericScore(riskLevel));
			}
			else
			{
				riskScore = new SecurityRiskScore(SecurityRiskLevel.Low, 10);
			}

			_logger.LogInformation("Calculated security risk: {RiskLevel} (Score: {Score})", riskScore.Level, riskScore.Score);

			return riskScore;
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "Failed to calculate security risk");
			throw;
		}
	}

	/// <summary>
	/// Generates security alerts from the threats this monitor stored when it detected them.
	/// </summary>
	/// <param name="alertRequest"> The security alert generation request with criteria. </param>
	/// <param name="cancellationToken"> The cancellation token to monitor for cancellation requests. </param>
	/// <returns>
	/// A task that represents the asynchronous operation. The task result contains the generated security alerts. Alerts are generated and,
	/// when enabled, stored in Elasticsearch and raised on <c>SecurityAlertGenerated</c>; this package does not deliver them to a
	/// notification channel. When no stored threat matches, the result holds no alert.
	/// </returns>
	/// <remarks>
	/// Reads every threat in the threat index, and in no other index, that was detected from
	/// <see cref="SecurityAlertRequest.StartTime"/> to <see cref="SecurityAlertRequest.EndTime"/> inclusive, whose type is one
	/// of the criteria's event types when any are given, and whose source is one of the criteria's target systems when any
	/// are given. The read is paged, oldest threat first, until no threat is left; there is no upper bound, so the window
	/// bounds the work. An alert's identifier is derived from the threat it reports, so a threat has one stored alert
	/// however often alerts are generated for it: a second call over the same window stores nothing new, raises
	/// <c>SecurityAlertGenerated</c> for nothing, and returns the alerts that already exist, as they are stored, with
	/// their current status. A threat index that does not exist yet holds no threats.
	/// </remarks>
	/// <exception cref="InvalidOperationException"> Thrown when Elasticsearch did not answer the threat search, or did not store a generated alert; a failed search is never reported as no threats. </exception>
	public async Task<SecurityAlertResult> GenerateSecurityAlertsAsync(
		SecurityAlertRequest alertRequest,
		CancellationToken cancellationToken)
	{
		const string What = "stored threats";
		ArgumentNullException.ThrowIfNull(alertRequest);

		_logger.LogDebug("Generating security alerts for criteria: {Criteria}", alertRequest.Criteria);

		try
		{
			var alertResult = new SecurityAlertResult { RequestId = alertRequest.RequestId, GenerationTimestamp = DateTimeOffset.UtcNow };

			// Query the stored threats the request selects
			var index = _indices.ThreatIndex;
			await EnsureIndexAsync(index, ThreatMappings, $"The search for {What} failed", cancellationToken).ConfigureAwait(false);
			var threats = new List<DetectedThreat>();
			var pages = ReadPagesAsync<DetectedThreat>(
				index,
				What,
				writer => WriteThreatQuery(writer, alertRequest),
				"detectedAt",
				"threatId",
				cancellationToken);
			await foreach (var page in pages.ConfigureAwait(false))
			{
				threats.AddRange(page.Select(static hit => hit.Source));
			}

			if (threats.Count != 0)
			{
				var alerts = await GenerateSecurityAlertsAsync(threats, alertRequest.MinimumSeverity, cancellationToken)
					.ConfigureAwait(false);
				alertResult.GeneratedAlerts = [.. alerts];
				alertResult.AlertCount = alertResult.GeneratedAlerts.Count;
			}

			_logger.LogInformation("Generated {AlertCount} security alerts", alertResult.AlertCount);

			return alertResult;
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "Failed to generate security alerts");
			throw;
		}
	}

	/// <summary>
	/// Updates threat intelligence data from external sources for enhanced detection capabilities.
	/// </summary>
	/// <param name="updateRequest"> The threat intelligence update request with source parameters. </param>
	/// <param name="cancellationToken"> The cancellation token to monitor for cancellation requests. </param>
	/// <returns>
	/// A task that represents the asynchronous operation. The task result contains the update result including the number of indicators
	/// updated and any errors encountered.
	/// </returns>
	public async Task<ThreatIntelligenceUpdateResult> UpdateThreatIntelligenceAsync(
		ThreatIntelligenceUpdateRequest updateRequest,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(updateRequest);

		_logger.LogInformation("Updating threat intelligence from source: {Source}", updateRequest.SourceName);

		try
		{
			var updateResult = new ThreatIntelligenceUpdateResult
			{
				RequestId = updateRequest.RequestId,
				UpdateStartTime = DateTimeOffset.UtcNow,
				SourceName = updateRequest.SourceName,
			};

			// Process threat intelligence indicators
			if (updateRequest.ThreatIndicators?.Count > 0)
			{
				var bulkResponse = await FrameworkDocumentTransport
					.BulkAsync(
						_elasticClient,
						_indices.ThreatIndicatorIndex,
						"index",
						updateRequest.ThreatIndicators.Select(static indicator => new KeyValuePair<string?, ThreatIndicator>(null, indicator)),
						FrameworkDocumentJson.For<ThreatIndicator>(),
						routing: null,
						configuration: null,
						cancellationToken)
					.ConfigureAwait(false);

				if (bulkResponse.Success)
				{
					updateResult.IndicatorsUpdated = updateRequest.ThreatIndicators.Count;
					updateResult.Success = true;
				}
				else
				{
					updateResult.Errors.Add($"Failed to update indicators: {bulkResponse.DebugInformation}");
				}
			}

			updateResult.UpdateEndTime = DateTimeOffset.UtcNow;
			updateResult.Duration = updateResult.UpdateEndTime - updateResult.UpdateStartTime;

			_logger.LogInformation("Threat intelligence update completed. Updated {Count} indicators", updateResult.IndicatorsUpdated);

			return updateResult;
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "Failed to update threat intelligence");
			throw;
		}
	}

	/// <summary>
	/// Analyzes an authentication event for security threats asynchronously.
	/// </summary>
	/// <param name="authenticationEvent"> The authentication event to analyze. </param>
	/// <param name="cancellationToken"> The cancellation token. </param>
	/// <returns> A task that represents the asynchronous operation. The task result contains the security analysis result. </returns>
	/// <remarks>
	/// A failed sign-in handed to this method is stored in the sign-in index under its event identifier, and is a
	/// threat once that index holds at least <see cref="SecurityMonitoringOptions.FailedLoginThreshold"/> failed
	/// sign-ins of the same user from the last 30 days, this one included. Detection therefore counts the sign-ins
	/// this method was handed and nothing else; a successful sign-in is neither stored nor counted. The store waits
	/// until the sign-in is searchable, which takes up to the index refresh interval. A detected threat is raised
	/// on <c>ThreatDetected</c> and then stored as a <see cref="DetectedThreat"/> in the threat index, where alert
	/// generation finds it. A sign-in store or read that fails is reported on the result (<c>HasError</c>), not as
	/// zero failed sign-ins.
	/// </remarks>
	/// <exception cref="ArgumentNullException"> Thrown when <paramref name="authenticationEvent" /> is null. </exception>
	/// <exception cref="InvalidOperationException"> Thrown when a threat was detected and Elasticsearch did not store it. </exception>
	public async Task<SecurityAnalysisResult> AnalyzeAuthenticationEventAsync(
		AuthenticationEvent authenticationEvent,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(authenticationEvent);

		SecurityAnalysisResult analysisResult;
		DetectedThreat? threat = null;

		try
		{
			_logger.LogDebug("Analyzing authentication event for user {UserId}", authenticationEvent.UserId);

			analysisResult = new SecurityAnalysisResult
			{
				EventId = authenticationEvent.Id,
				AnalysisTimestamp = DateTimeOffset.UtcNow,
				EventType = "Authentication",
			};

			// Analyze failed login attempts
			if (!authenticationEvent.Success)
			{
				var failedAttempts = await StoreAndCountFailedSignInsAsync(authenticationEvent, cancellationToken).ConfigureAwait(false);
				if (failedAttempts >= Configuration.FailedLoginThreshold)
				{
					analysisResult.ThreatDetected = true;
					analysisResult.ThreatType = nameof(ThreatType.UnauthorizedAccess);
					analysisResult.RiskLevel = SecurityRiskLevel.High;

					var description = $"Multiple failed login attempts detected for user {authenticationEvent.UserId}";
					threat = new DetectedThreat
					{
						ThreatId = Guid.NewGuid(),
						ThreatType = nameof(ThreatType.UnauthorizedAccess),
						Severity = nameof(SecurityRiskLevel.High),
						Description = description,
						Source = DetectionSource,
						DetectedAt = DateTimeOffset.UtcNow,
						Confidence = 1.0,
					};

					OnThreatDetected(new ThreatDetectedEventArgs(ThreatType.UnauthorizedAccess, description));
				}
			}
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "Error analyzing authentication event");
			return new SecurityAnalysisResult
			{
				EventId = authenticationEvent.Id,
				AnalysisTimestamp = DateTimeOffset.UtcNow,
				EventType = "Authentication",
				HasError = true,
				ErrorMessage = ex.Message,
			};
		}

		// Outside the handler above: a detected threat that was not stored is an error the caller sees, because
		// alert generation reads stored threats and would otherwise never learn of this one.
		if (threat is not null)
		{
			await StoreThreatAsync(threat, cancellationToken).ConfigureAwait(false);
		}

		return analysisResult;
	}

	/// <summary>
	/// Calculates the security risk level based on provided events and context.
	/// </summary>
	/// <param name="events"> The security events to analyze. </param>
	/// <param name="context"> The analysis context. </param>
	/// <param name="cancellationToken"> The cancellation token. </param>
	/// <returns> A task that represents the asynchronous operation. The task result contains the calculated security risk level. </returns>
	/// <exception cref="ArgumentNullException"> Thrown when <paramref name="events" /> is null. </exception>
	public Task<SecurityRiskLevel> CalculateSecurityRiskAsync(
		IEnumerable<ElasticsearchSecurityEvent> events,
		SecurityAnalysisContext? context, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(events);

		try
		{
			var eventList = events.ToList();
			if (eventList.Count == 0)
			{
				return Task.FromResult(SecurityRiskLevel.Low);
			}

			_logger.LogDebug("Calculating security risk for {EventCount} events", eventList.Count);

			var riskScore = 0;
			var criticalEvents = 0;
			var highRiskEvents = 0;

			foreach (var securityEvent in eventList)
			{
				switch (securityEvent.Severity?.ToUpper(System.Globalization.CultureInfo.CurrentCulture))
				{
					case "CRITICAL":
						riskScore += 10;
						criticalEvents++;
						break;

					case "HIGH":
						riskScore += 5;
						highRiskEvents++;
						break;

					case "MEDIUM":
						riskScore += 2;
						break;

					case "LOW":
						riskScore++;
						break;
					default:
						break;
				}
			}

			// Apply context-based adjustments
			if (context != null)
			{
				if (context.IsHighValueTarget)
				{
					riskScore = (int)(riskScore * 1.5);
				}

				if (context.HasRecentIncidents)
				{
					riskScore = (int)(riskScore * 1.2);
				}
			}

			// Determine final risk level
			SecurityRiskLevel finalRiskLevel;
			if (criticalEvents > 0 || riskScore >= 50)
			{
				finalRiskLevel = SecurityRiskLevel.Critical;
			}
			else if (highRiskEvents > 3 || riskScore >= 25)
			{
				finalRiskLevel = SecurityRiskLevel.High;
			}
			else if (riskScore >= 10)
			{
				finalRiskLevel = SecurityRiskLevel.Medium;
			}
			else
			{
				finalRiskLevel = SecurityRiskLevel.Low;
			}

			_logger.LogInformation("Calculated security risk level: {RiskLevel} (Score: {RiskScore})", finalRiskLevel, riskScore);

			return Task.FromResult(finalRiskLevel);
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "Error calculating security risk");
			return Task.FromResult(SecurityRiskLevel.High); // Default to high risk on error for safety
		}
	}

	/// <summary>
	/// Generates security alerts based on detected threats and risk levels.
	/// </summary>
	/// <param name="threats"> The detected threats. </param>
	/// <param name="riskLevel"> The overall risk level. </param>
	/// <param name="cancellationToken"> The cancellation token. </param>
	/// <returns> A task that represents the asynchronous operation. The task result contains the generated security alerts. </returns>
	/// <remarks>
	/// <para>
	/// An alert's identifier is derived from the identifier of the threat it reports and the alert type, so the
	/// same threat always yields the same alert. A threat without an identifier (<see cref="Guid.Empty"/>) cannot
	/// be recognised again and gets a new alert identifier on every call.
	/// </para>
	/// <para>
	/// Each alert is generated with the status <see cref="SecurityAlertStatus.Pending"/>. When
	/// <see cref="SecurityMonitoringOptions.StoreAlertsInElasticsearch"/> is set, the alerts are stored in the alert
	/// index under their alert identifier, only where no alert has that identifier yet, before
	/// <c>SecurityAlertGenerated</c> is raised. An alert that already exists is not written and not announced
	/// again; the returned collection holds it as it is stored, with its current status. An alert that is not
	/// stored is never processed, and with storing turned off every call generates and announces every alert.
	/// </para>
	/// </remarks>
	/// <exception cref="ArgumentNullException"> Thrown when <paramref name="threats" /> is null. </exception>
	/// <exception cref="InvalidOperationException"> Thrown when Elasticsearch did not store every generated alert. </exception>
	public async Task<IEnumerable<SecurityAlert>> GenerateSecurityAlertsAsync(
		IEnumerable<DetectedThreat> threats,
		SecurityRiskLevel riskLevel, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(threats);

		try
		{
			var alerts = threats
				.Select(threat => new SecurityAlert
				{
					AlertId = AlertIdFor(threat),
					AlertType = threat.ThreatType,
					Severity = (SecurityEventSeverity)DetermineAlertSeverity(threat, riskLevel),
					Description = GenerateAlertDescription(threat),
					Timestamp = DateTimeOffset.UtcNow,
					Status = SecurityAlertStatus.Pending,
				})
				.DistinctBy(static alert => alert.AlertId)
				.ToList();

			_logger.LogInformation("Generating security alerts for {ThreatCount} threats with risk level {RiskLevel}", alerts.Count,
				riskLevel);

			// Store alerts in Elasticsearch if configured. An alert that already existed is replaced, in what is
			// returned, by the stored alert, and is not announced again.
			var created = alerts;
			if (Configuration.StoreAlertsInElasticsearch && alerts.Count > 0)
			{
				var existing = await StoreAlertsAsync(alerts, cancellationToken).ConfigureAwait(false);
				created = alerts.Where(alert => !existing.ContainsKey(alert.AlertId)).ToList();
				alerts = alerts.Select(alert => existing.GetValueOrDefault(alert.AlertId, alert)).ToList();
			}

			// Raise event for each alert generated
			foreach (var alert in created)
			{
				OnSecurityAlertGenerated(new SecurityAlertGeneratedEventArgs(alert));
			}

			_logger.LogInformation("Generated {AlertCount} security alerts", alerts.Count);

			return alerts;
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "Error generating security alerts");
			throw;
		}
	}

	// Processing is in-process: it logs, and raises the automated-response event for a high-priority alert.
	// False when the response threw: the alert is then not recorded as processed.
	private bool ProcessSecurityAlert(SecurityAlert alert)
	{
		try
		{
			if ((int)alert.Severity >= (int)SecurityRiskLevel.High)
			{
				ProcessHighPriorityAlert(alert);
			}
			else
			{
				ProcessStandardAlert(alert);
			}

			return true;
		}
		catch (Exception ex)
		{
			_logger.LogError(
				ex,
				"The response to security alert {AlertId} failed; the alert stays claimed and is processed again once its claim lease has run out",
				alert.AlertId);
			return false;
		}
	}

	// The same threat and alert type always give the same identifier, so a threat has one alert. A threat that
	// carries no identifier cannot be recognised again and gets a new one each time.
	internal static Guid AlertIdFor(DetectedThreat threat)
	{
		if (threat.ThreatId == Guid.Empty)
		{
			return Guid.NewGuid();
		}

		Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
		_ = SHA256.HashData(Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{threat.ThreatId:N}|{threat.ThreatType}")), hash);
		return new Guid(hash[..16]);
	}

	private static SecurityRiskLevel ParseSeverityLevel(string severity) =>
		severity?.ToUpper(System.Globalization.CultureInfo.CurrentCulture) switch
		{
			"CRITICAL" => SecurityRiskLevel.Critical,
			"HIGH" => SecurityRiskLevel.High,
			"MEDIUM" => SecurityRiskLevel.Medium,
			"LOW" => SecurityRiskLevel.Low,
			_ => SecurityRiskLevel.Low,
		};

	private static ThreatType ParseThreatType(string threatType) =>
		threatType?.ToUpper(System.Globalization.CultureInfo.CurrentCulture) switch
		{
			"MALWARE" => ThreatType.Malware,
			"DATAEXFILTRATION" => ThreatType.DataExfiltration,
			"UNAUTHORIZEDACCESS" => ThreatType.UnauthorizedAccess,
			"DENIALOFSERVICE" => ThreatType.DenialOfService,
			"PRIVILEGEESCALATION" => ThreatType.PrivilegeEscalation,
			_ => ThreatType.Other,
		};

	private static string GenerateAlertDescription(DetectedThreat threat) =>
		$"Security threat detected: {threat.ThreatType} - {threat.Description}";

	private static int CalculateNumericScore(SecurityRiskLevel riskLevel) =>
		riskLevel switch
		{
			SecurityRiskLevel.Low => 10,
			SecurityRiskLevel.Medium => 35,
			SecurityRiskLevel.High => 70,
			SecurityRiskLevel.Critical => 95,
			_ => 10,
		};

	// The request's window is the instants it names, both inclusive; its criteria narrow the search further. A
	// document without a threat identifier is not a threat.
	internal static void WriteThreatQuery(Utf8JsonWriter writer, SecurityAlertRequest alertRequest)
	{
		writer.WriteStartObject("query");
		writer.WriteStartObject("bool");
		writer.WriteStartArray("filter");

		writer.WriteStartObject();
		writer.WriteStartObject("exists");
		writer.WriteString("field", "threatId");
		writer.WriteEndObject();
		writer.WriteEndObject();

		FrameworkDocumentTransport.WriteRangeClause(
			writer,
			"detectedAt",
			alertRequest.StartTime.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
			alertRequest.EndTime.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
		WriteTermsClause(writer, "threatType", alertRequest.Criteria.EventTypes);
		WriteTermsClause(writer, "source", alertRequest.Criteria.TargetSystems);

		writer.WriteEndArray();
		writer.WriteEndObject();
		writer.WriteEndObject();
	}

	private static void WriteTermsClause(Utf8JsonWriter writer, string field, List<string> values)
	{
		if (values.Count == 0)
		{
			return;
		}

		writer.WriteStartObject();
		writer.WriteStartObject("terms");
		writer.WriteStartArray(field);
		foreach (var value in values)
		{
			writer.WriteStringValue(value);
		}

		writer.WriteEndArray();
		writer.WriteEndObject();
		writer.WriteEndObject();
	}

	// Stores the failed sign-in under its event identifier, so analyzing one event twice counts it once, and waits
	// until it is searchable, so the count below includes it and the ones stored just before it. The count stops at
	// the threshold: nothing reads past it. A failure reaches the analysis, which reports it on its result; it is
	// never counted as zero failed sign-ins.
	private async Task<int> StoreAndCountFailedSignInsAsync(AuthenticationEvent signIn, CancellationToken cancellationToken)
	{
		var index = _indices.SignInIndex;
		await EnsureIndexAsync(index, SignInMappings, "The failed sign-in was not stored", cancellationToken).ConfigureAwait(false);

		var stored = await FrameworkDocumentTransport
			.WriteAsync(
				_elasticClient,
				index,
				signIn.EventId,
				signIn,
				FrameworkDocumentJson.For<AuthenticationEvent>(),
				query: "refresh=wait_for",
				configuration: null,
				cancellationToken)
			.ConfigureAwait(false);
		if (!stored.Success)
		{
			throw new InvalidOperationException($"The failed sign-in was not stored: {stored.DebugInformation}");
		}

		var threshold = Configuration.FailedLoginThreshold;
		var signIns = await SearchAsync<AuthenticationEvent>(
				index,
				"stored sign-ins",
				writer =>
				{
					writer.WriteNumber("size", threshold);
					writer.WriteBoolean("_source", false);
					writer.WriteStartObject("query");
					writer.WriteStartObject("bool");
					writer.WriteStartArray("filter");
					ManagementDocumentTransport.WriteTermQuery(writer, "userId", signIn.UserId);
					writer.WriteStartObject();
					writer.WriteStartObject("term");
					writer.WriteBoolean("success", false);
					writer.WriteEndObject();
					writer.WriteEndObject();
					FrameworkDocumentTransport.WriteRangeClause(writer, "timestamp", "now-30d", lte: null);
					writer.WriteEndArray();
					writer.WriteEndObject();
					writer.WriteEndObject();
				},
				cancellationToken)
			.ConfigureAwait(false);

		return signIns.Returned;
	}

	// An index that does not exist yet holds nothing. Any other unanswered search is an error, not an empty result.
	private async Task<DocumentSearchResult<T>> SearchAsync<T>(
		string index,
		string what,
		Action<Utf8JsonWriter> writeBody,
		CancellationToken cancellationToken)
	{
		var response = await FrameworkDocumentTransport
			.SearchAsync(_elasticClient, index, writeBody, FrameworkDocumentJson.For<T>(), scroll: null, cancellationToken)
			.ConfigureAwait(false);
		if (response.Success || response.StatusCode == 404)
		{
			return response;
		}

		throw new InvalidOperationException($"The search for {what} failed: {response.DebugInformation}");
	}

	// Reads everything a query selects, one page at a time, in the order of a date field with an identifier field
	// as the tie-break. Each page starts after the last document of the page before, so a document is returned once
	// however the index changes between pages.
	private async IAsyncEnumerable<IReadOnlyList<DocumentHit<T>>> ReadPagesAsync<T>(
		string index,
		string what,
		Action<Utf8JsonWriter> writeQuery,
		string orderField,
		string tieBreakField,
		[EnumeratorCancellation] CancellationToken cancellationToken)
	{
		string? after = null;
		while (true)
		{
			var searchAfter = after;
			var page = await SearchAsync<T>(
					index,
					what,
					writer =>
					{
						writer.WriteNumber("size", PageSize);
						writer.WriteBoolean("seq_no_primary_term", true);
						writeQuery(writer);
						writer.WriteStartArray("sort");
						writer.WriteStartObject();
						writer.WriteString(orderField, "asc");
						writer.WriteEndObject();
						writer.WriteStartObject();
						writer.WriteString(tieBreakField, "asc");
						writer.WriteEndObject();
						writer.WriteEndArray();
						if (searchAfter is not null)
						{
							writer.WritePropertyName("search_after");
							writer.WriteRawValue(searchAfter);
						}
					},
					cancellationToken)
				.ConfigureAwait(false);

			if (page.Hits.Count != 0)
			{
				yield return page.Hits;
			}

			if (page.Returned < PageSize || page.LastSort is null)
			{
				yield break;
			}

			after = page.LastSort;
		}
	}

	internal IAsyncEnumerable<IReadOnlyList<DocumentHit<SecurityAlert>>> ReadClaimableAlertsAsync(CancellationToken cancellationToken) =>
		ReadClaimableAlertsCoreAsync(cancellationToken);

	private async IAsyncEnumerable<IReadOnlyList<DocumentHit<SecurityAlert>>> ReadClaimableAlertsCoreAsync(
		[EnumeratorCancellation] CancellationToken cancellationToken)
	{
		const string What = "pending security alerts";
		var index = _indices.AlertIndex;
		await EnsureIndexAsync(index, AlertMappings, $"The search for {What} failed", cancellationToken).ConfigureAwait(false);

		var pages = ReadPagesAsync<SecurityAlert>(
			index,
			What,
			WriteClaimableQuery,
			"detectedAt",
			"alertId",
			cancellationToken);
		await foreach (var page in pages.ConfigureAwait(false))
		{
			yield return page;
		}
	}

	// Pending, or claimed longer ago than the lease. "now" is Elasticsearch's, as is the instant a claim records.
	private void WriteClaimableQuery(Utf8JsonWriter writer)
	{
		writer.WriteStartObject("query");
		writer.WriteStartObject("bool");
		writer.WriteNumber("minimum_should_match", 1);
		writer.WriteStartArray("should");
		ManagementDocumentTransport.WriteTermQuery(writer, "status", nameof(SecurityAlertStatus.Pending));
		writer.WriteStartObject();
		writer.WriteStartObject("bool");
		writer.WriteStartArray("filter");
		ManagementDocumentTransport.WriteTermQuery(writer, "status", nameof(SecurityAlertStatus.Claimed));
		writer.WriteStartObject();
		writer.WriteStartObject("range");
		writer.WriteStartObject("claimedAt");
		writer.WriteString("lt", string.Create(CultureInfo.InvariantCulture, $"now-{_leaseSeconds}s"));
		writer.WriteEndObject();
		writer.WriteEndObject();
		writer.WriteEndObject();
		writer.WriteEndArray();
		writer.WriteEndObject();
		writer.WriteEndObject();
		writer.WriteEndArray();
		writer.WriteEndObject();
		writer.WriteEndObject();
	}

	/// <summary>
	/// Records that the alert a claim holds was processed, on the condition that the alert has not changed since
	/// the claim was written.
	/// </summary>
	/// <returns>
	/// <see langword="true"/> when the completion was recorded. <see langword="false"/>, with a warning logged, when
	/// the alert changed after the claim: another host took the claim over once its lease had run out, and that
	/// host now owns the alert.
	/// </returns>
	internal async Task<bool> TryCompleteAlertAsync(AlertClaim claim, CancellationToken cancellationToken)
	{
		var response = await _elasticClient.Transport
			.RequestAsync<BytesResponse>(
				Elastic.Transport.HttpMethod.POST,
				$"/{Uri.EscapeDataString(_indices.AlertIndex)}/_update/{Uri.EscapeDataString(claim.AlertDocumentId)}?if_seq_no={claim.SeqNo}&if_primary_term={claim.PrimaryTerm}",
				PostData.Bytes(MarkProcessed),
				cancellationToken)
			.ConfigureAwait(false);
		if (response.ApiCallDetails.HasSuccessfulStatusCode)
		{
			return true;
		}

		if (response.ApiCallDetails.HttpStatusCode == 409)
		{
			_logger.LogWarning(
				"The claim on security alert {AlertId} was taken over, or the alert was changed, after this host claimed it: its completion was not recorded here. The response ran on this host and runs again on the host that now holds the claim",
				claim.AlertDocumentId);
			return false;
		}

		throw new InvalidOperationException(
			$"The security alert {claim.AlertDocumentId} was not marked processed: {response.ApiCallDetails.DebugInformation}");
	}

	/// <inheritdoc />
	/// <remarks>
	/// One delete-by-query over the sign-in index for sign-ins whose timestamp is older than
	/// <see cref="SecurityMonitoringOptions.SignInRetentionPeriod"/> by Elasticsearch's clock, limited to
	/// <see cref="SignInDeleteLimit"/> documents; a later call deletes the next ones. A sign-in index that does
	/// not exist yet holds nothing to delete.
	/// </remarks>
	/// <exception cref="InvalidOperationException"> Thrown when Elasticsearch did not carry out the deletion. </exception>
	public async Task<long> DeleteExpiredSignInsAsync(CancellationToken cancellationToken)
	{
		var buffer = new ArrayBufferWriter<byte>();
		using (var writer = new Utf8JsonWriter(buffer))
		{
			writer.WriteStartObject();
			writer.WriteStartObject("query");
			writer.WriteStartObject("range");
			writer.WriteStartObject("timestamp");
			writer.WriteString("lt", string.Create(CultureInfo.InvariantCulture, $"now-{_signInRetentionSeconds}s"));
			writer.WriteEndObject();
			writer.WriteEndObject();
			writer.WriteEndObject();
			writer.WriteEndObject();
		}

		var response = await _elasticClient.Transport
			.RequestAsync<BytesResponse>(
				Elastic.Transport.HttpMethod.POST,
				string.Create(CultureInfo.InvariantCulture, $"/{Uri.EscapeDataString(_indices.SignInIndex)}/_delete_by_query?conflicts=proceed&max_docs={SignInDeleteLimit}"),
				PostData.ReadOnlyMemory(buffer.WrittenMemory),
				cancellationToken)
			.ConfigureAwait(false);
		if (response.ApiCallDetails.HttpStatusCode == 404)
		{
			return 0;
		}

		if (!response.ApiCallDetails.HasSuccessfulStatusCode || response.Body is not { Length: > 0 })
		{
			throw new InvalidOperationException(
				$"Stored failed sign-ins older than the retention period were not deleted: {response.ApiCallDetails.DebugInformation}");
		}

		using var result = JsonDocument.Parse(response.Body);
		return result.RootElement.TryGetProperty("deleted", out var deleted) && deleted.TryGetInt64(out var count) ? count : 0;
	}

	/// <summary>
	/// Claims one alert that was read as claimable, on the condition that it has not changed since it was read.
	/// The claim marks the alert claimed and records this monitor and, by Elasticsearch's clock, the instant.
	/// </summary>
	/// <returns>
	/// The claim, carrying the document version it wrote, or <see langword="null"/> when another caller changed the
	/// alert first. Elasticsearch accepts the write of exactly one caller per version of a document.
	/// </returns>
	internal async Task<AlertClaim?> TryClaimAlertAsync(DocumentHit<SecurityAlert> hit, CancellationToken cancellationToken)
	{
		var index = _indices.AlertIndex;
		if (hit.Id is null || hit.SeqNo is not { } sequence || hit.PrimaryTerm is not { } term)
		{
			throw new InvalidOperationException("A security alert was read without its identifier or version, so it cannot be claimed.");
		}

		var buffer = new ArrayBufferWriter<byte>();
		using (var writer = new Utf8JsonWriter(buffer))
		{
			writer.WriteStartObject();
			writer.WriteStartObject("script");
			writer.WriteString("lang", "painless");
			writer.WriteString("source", ClaimScript);
			writer.WriteStartObject("params");
			writer.WriteString("claimant", _claimant);
			writer.WriteEndObject();
			writer.WriteEndObject();
			writer.WriteEndObject();
		}

		var response = await _elasticClient.Transport
			.RequestAsync<BytesResponse>(
				Elastic.Transport.HttpMethod.POST,
				$"/{Uri.EscapeDataString(index)}/_update/{Uri.EscapeDataString(hit.Id)}?if_seq_no={sequence}&if_primary_term={term}",
				PostData.ReadOnlyMemory(buffer.WrittenMemory),
				cancellationToken)
			.ConfigureAwait(false);
		if (response.ApiCallDetails.HasSuccessfulStatusCode)
		{
			// The version the claim wrote is what the completion is conditional on.
			using var written = JsonDocument.Parse(response.Body);
			if (written.RootElement.TryGetProperty("_seq_no", out var claimedSequence) && claimedSequence.TryGetInt64(out var claimSequence)
				&& written.RootElement.TryGetProperty("_primary_term", out var claimedTerm) && claimedTerm.TryGetInt64(out var claimTerm))
			{
				return new AlertClaim(hit.Id, claimSequence, claimTerm);
			}

			throw new InvalidOperationException($"The claim on security alert {hit.Id} was accepted without the version it wrote, so its completion cannot be recorded.");
		}

		if (response.ApiCallDetails.HttpStatusCode == 409)
		{
			return null;
		}

		throw new InvalidOperationException($"The security alert {hit.Id} was not claimed: {response.ApiCallDetails.DebugInformation}");
	}

	// Creates the index if it is absent, then declares the fields in either case; the index may already exist.
	// Declaring the same fields again changes nothing. Done once per index for the life of this monitor.
	private async Task EnsureIndexAsync(string index, byte[] mappings, string failure, CancellationToken cancellationToken)
	{
		if (_preparedIndices.ContainsKey(index))
		{
			return;
		}

		_ = await _elasticClient.Transport
			.RequestAsync<BytesResponse>(Elastic.Transport.HttpMethod.PUT, "/" + Uri.EscapeDataString(index), cancellationToken)
			.ConfigureAwait(false);
		var mapped = await _elasticClient.Transport
			.RequestAsync<BytesResponse>(
				Elastic.Transport.HttpMethod.PUT,
				$"/{Uri.EscapeDataString(index)}/_mapping",
				PostData.Bytes(mappings),
				cancellationToken)
			.ConfigureAwait(false);
		if (!mapped.ApiCallDetails.HasSuccessfulStatusCode)
		{
			throw new InvalidOperationException(
				$"{failure}: the index '{index}' could not be prepared: {mapped.ApiCallDetails.DebugInformation}");
		}

		_preparedIndices[index] = true;
	}

	private async Task StoreThreatAsync(DetectedThreat threat, CancellationToken cancellationToken)
	{
		var index = _indices.ThreatIndex;
		await EnsureIndexAsync(index, ThreatMappings, "The detected threat was not stored", cancellationToken).ConfigureAwait(false);

		var response = await FrameworkDocumentTransport
			.WriteAsync(
				_elasticClient,
				index,
				id: null,
				threat,
				FrameworkDocumentJson.For<DetectedThreat>(),
				query: null,
				configuration: null,
				cancellationToken)
			.ConfigureAwait(false);
		if (!response.Success)
		{
			throw new InvalidOperationException($"The detected threat was not stored: {response.DebugInformation}");
		}
	}

	private SecurityRiskLevel DetermineAlertSeverity(DetectedThreat threat, SecurityRiskLevel contextRiskLevel)
	{
		// Convert string severity to SecurityRiskLevel for comparison
		var threatSeverity = ParseSeverityLevel(threat.Severity);

		// Logic to determine alert severity based on threat and context
		return threatSeverity >= SecurityRiskLevel.High || contextRiskLevel >= SecurityRiskLevel.High
			? SecurityRiskLevel.High
			: SecurityRiskLevel.Medium;
	}

	// Each alert is stored under its alert identifier and only if no document has that identifier yet. An alert
	// that already exists is left as it is and returned, as stored, keyed by its identifier. An alert
	// Elasticsearch did not store is an error the generating call throws: the processing read would never find it.
	private async Task<Dictionary<Guid, SecurityAlert>> StoreAlertsAsync(List<SecurityAlert> alerts, CancellationToken cancellationToken)
	{
		const string Failure = "The generated security alerts were not stored";
		var index = _indices.AlertIndex;
		await EnsureIndexAsync(index, AlertMappings, Failure, cancellationToken).ConfigureAwait(false);

		var existing = new Dictionary<Guid, SecurityAlert>();
		var stored = 0;
		foreach (var batch in alerts.Chunk(AlertStoreBatchSize))
		{
			var bulkResponse = await FrameworkDocumentTransport
				.BulkAsync(
					_elasticClient,
					index,
					"create",
					batch.Select(static alert => new KeyValuePair<string?, SecurityAlert>(alert.AlertId.ToString(), alert)),
					FrameworkDocumentJson.For<SecurityAlert>(),
					routing: null,
					configuration: null,
					cancellationToken)
				.ConfigureAwait(false);

			// A conflict on a create-only write is the answer "this alert exists"; anything else that is not a
			// success, or an answer that does not account for every alert, is a failure.
			var conflicts = bulkResponse.Items.Where(static item => item.Status == 409).Select(static item => item.Id).OfType<string>().ToList();
			var failed = bulkResponse.Items.Count(static item => item.HasError && item.Status != 409);
			if (bulkResponse.Items.Count != batch.Length || failed != 0)
			{
				stored += bulkResponse.Items.Count(static item => !item.HasError);
				throw new InvalidOperationException(
					$"{Failure}: {stored} of {alerts.Count} were stored: {bulkResponse.DebugInformation}");
			}

			stored += batch.Length - conflicts.Count;
			if (conflicts.Count != 0)
			{
				await ReadStoredAlertsAsync(index, conflicts, existing, cancellationToken).ConfigureAwait(false);
			}
		}

		return existing;
	}

	// Reads alerts by identifier in real time, so one stored a moment ago by another host is found.
	private async Task ReadStoredAlertsAsync(string index, List<string> ids, Dictionary<Guid, SecurityAlert> into, CancellationToken cancellationToken)
	{
		var buffer = new ArrayBufferWriter<byte>();
		using (var writer = new Utf8JsonWriter(buffer))
		{
			writer.WriteStartObject();
			writer.WriteStartArray("ids");
			foreach (var id in ids)
			{
				writer.WriteStringValue(id);
			}

			writer.WriteEndArray();
			writer.WriteEndObject();
		}

		var response = await _elasticClient.Transport
			.RequestAsync<BytesResponse>(
				Elastic.Transport.HttpMethod.POST,
				$"/{Uri.EscapeDataString(index)}/_mget",
				PostData.ReadOnlyMemory(buffer.WrittenMemory),
				cancellationToken)
			.ConfigureAwait(false);
		if (!response.ApiCallDetails.HasSuccessfulStatusCode || response.Body is not { Length: > 0 })
		{
			throw new InvalidOperationException($"The security alerts that already exist were not read: {response.ApiCallDetails.DebugInformation}");
		}

		var read = 0;
		using var result = JsonDocument.Parse(response.Body);
		if (result.RootElement.TryGetProperty("docs", out var documents) && documents.ValueKind == JsonValueKind.Array)
		{
			foreach (var document in documents.EnumerateArray())
			{
				if (document.TryGetProperty("_source", out var source) && source.ValueKind == JsonValueKind.Object
					&& source.Deserialize(FrameworkDocumentJson.For<SecurityAlert>()) is { } alert)
				{
					into[alert.AlertId] = alert;
					read++;
				}
			}
		}

		if (read != ids.Count)
		{
			throw new InvalidOperationException($"The security alerts that already exist were not read: {read} of {ids.Count} were returned.");
		}
	}

	private void ProcessHighPriorityAlert(SecurityAlert alert)
	{
		_logger.LogWarning("Processing high-priority security alert: {AlertType}", alert.AlertType);

		if (Configuration.AutomatedResponseEnabled)
		{
			TriggerAutomatedResponse(alert);
		}
	}

	private void ProcessStandardAlert(SecurityAlert alert) =>
		_logger.LogInformation("Processing standard security alert: {AlertType}", alert.AlertType);

	// A responder that throws is not caught here: the alert must not be recorded as processed.
	private void TriggerAutomatedResponse(SecurityAlert alert)
	{
		_logger.LogInformation("Triggering automated response for alert {AlertId}", alert.AlertId);

		OnAutomatedResponseTriggered(new AutomatedResponseTriggeredEventArgs(ParseThreatType(alert.AlertType)));
	}

	private void OnThreatDetected(ThreatDetectedEventArgs e) => ThreatDetected?.Invoke(this, e);

	private void OnAnomalyDetected(AnomalyDetectedEventArgs e) => AnomalyDetected?.Invoke(this, e);

	private void OnSecurityAlertGenerated(SecurityAlertGeneratedEventArgs e) => SecurityAlertGenerated?.Invoke(this, e);

	private void OnAutomatedResponseTriggered(AutomatedResponseTriggeredEventArgs e) => AutomatedResponseTriggered?.Invoke(this, e);
}
