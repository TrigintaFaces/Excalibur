// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using Excalibur.Dispatch;

namespace Excalibur.A3.Audit.Events;

/// <summary>
/// Represents an audited activity, capturing details about a user activity within the system for auditing purposes.
/// </summary>
public interface IActivityAudited : IDomainEvent, IAuditIdentity, IAuditContext, IAuditResult
{
	/// <summary>
	/// Gets the correlation ID used to trace the activity across distributed systems or services.
	/// </summary>
	/// <remarks>
	/// Redeclared only to resolve the ambiguity between <see cref="IDomainEvent.CorrelationId"/> and
	/// <see cref="IAuditContext.CorrelationId"/>, which this interface inherits from both. It is the
	/// SAME type as both — <see langword="string"/>.
	/// <para>
	/// It was <c>new Guid CorrelationId</c>, which made the same property name carry two different types
	/// on one object: a caller holding <see cref="IDomainEvent"/> saw <see langword="string"/>, a caller
	/// holding this interface saw <see cref="Guid"/>, and which one applied depended on the reference
	/// being held. The audit column it lands in is <c>NVARCHAR(64) NULL</c>, so the string was always the
	/// storage shape, and the <see cref="Guid"/> forced a <c>Guid.Empty</c> sentinel whenever a request
	/// carried no correlation id — indistinguishable from one that genuinely stored an empty value.
	/// </para>
	/// </remarks>
	/// <value>The correlation ID used to trace the activity across distributed systems or services.</value>
	new string? CorrelationId { get; init; }
}
