// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using System.ComponentModel.DataAnnotations;

namespace Excalibur.AuditLogging.Splunk;

/// <summary>
/// Connection and endpoint options for the Splunk HEC exporter.
/// </summary>
/// <remarks>
/// Follows the <c>OtlpExporterOptions</c> pattern of separating endpoint/protocol from batching configuration.
/// </remarks>
public sealed class SplunkConnectionOptions
{
	/// <summary>
	/// Gets or sets the Splunk HEC endpoint URL (e.g., "https://splunk.example.com:8088/services/collector").
	/// </summary>
	/// <value>
	/// The HEC endpoint, or <see langword="null" /> before configuration has supplied one.
	/// </value>
	/// <remarks>
	/// Not <c>required</c>, deliberately. <see cref="SplunkConnectionOptionsValidator" /> already rejects a
	/// null endpoint at start-up and is registered with <c>ValidateOnStart()</c>, so the guarantee is
	/// unchanged — and a <c>required</c> member cannot be satisfied by a configuration binder, which
	/// assigns properties after constructing the object. Keeping it would make this type bindable only by
	/// the reflection-based binder, costing the ahead-of-time path for a check the validator already makes.
	/// </remarks>
	[Required]
	public Uri? HecEndpoint { get; set; }

	/// <summary>
	/// Gets or sets the HEC authentication token.
	/// </summary>
	/// <value>
	/// The HEC token, or <see langword="null" /> before configuration has supplied one.
	/// </value>
	/// <remarks>
	/// Not <c>required</c>, for the reason given on <see cref="HecEndpoint" />. The validator's check is
	/// also stronger than the modifier: it rejects a whitespace-only token, which <c>required</c> cannot.
	/// </remarks>
	[Required]
	public string? HecToken { get; set; }

	/// <summary>
	/// Gets or sets whether to validate the SSL certificate of the HEC endpoint.
	/// Defaults to true. Set to false only for development/testing.
	/// </summary>
	public bool ValidateCertificate { get; set; } = true;

	/// <summary>
	/// Gets or sets whether to enable gzip compression for requests.
	/// Defaults to true for batch requests.
	/// </summary>
	public bool EnableCompression { get; set; } = true;
}
