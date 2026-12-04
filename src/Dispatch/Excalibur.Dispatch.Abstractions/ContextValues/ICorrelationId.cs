// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


namespace Excalibur.Dispatch;

/// <summary>
/// Represents a correlation identifier used to track operations.
/// </summary>
/// <remarks>
/// <para>
/// The value is a <see cref="string"/>, and it is a string at every other tier: the inbound
/// <c>X-Correlation-Id</c> header, <see cref="IMessageContext.CorrelationId"/>, a domain event's
/// correlation id, and the 64-character column that stores it. A caller's
/// <c>order-abc-123</c> therefore survives the whole path unchanged.
/// </para>
/// <para>
/// <strong>It was a <see cref="Guid"/>, and that was the defect.</strong> A producer reading an
/// inbound header that did not parse as a GUID had only two options — fabricate or throw — and the
/// shipped web entry points fabricated, so a caller who supplied an identifier of their own got an
/// unrelated one back with no error and no log. Use <c>CorrelationId.FromInboundHeader</c> at a trust
/// boundary; it holds the one definition of that policy.
/// </para>
/// </remarks>
public interface ICorrelationId
{
	/// <summary>
	/// Gets or sets the correlation identifier value.
	/// </summary>
	/// <value>
	/// The identifier correlating related operations. Never <see langword="null"/> or empty: a producer
	/// that has nothing to preserve generates one.
	/// </value>
	string Value { get; set; }
}
