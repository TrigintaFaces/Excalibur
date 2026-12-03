// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


namespace Excalibur.Dispatch.Options.Middleware;

/// <summary>
/// Configuration options for contract version check middleware.
/// </summary>
public sealed class ContractVersionCheckOptions
{
	// Null until the first reader is declared, so a host that declares none pays one null check per message.
	private Dictionary<Type, Func<IDispatchMessage, string?>>? _versionReaders;

	/// <summary>
	/// Gets or sets a value indicating whether contract version checking is enabled.
	/// </summary>
	/// <value> Default is true. </value>
	public bool Enabled { get; set; } = true;

	/// <summary>
	/// Gets or sets a value indicating whether explicit versions are required.
	/// </summary>
	/// <value> Default is false. </value>
	public bool RequireExplicitVersions { get; set; }

	/// <summary>
	/// Gets or sets a value indicating whether to fail on incompatible versions.
	/// </summary>
	/// <value> Default is true. </value>
	public bool FailOnIncompatibleVersions { get; set; } = true;

	/// <summary>
	/// Gets or sets a value indicating whether to fail on unknown versions.
	/// </summary>
	/// <value> Default is false. </value>
	public bool FailOnUnknownVersions { get; set; }

	/// <summary>
	/// Gets or sets a value indicating whether to record deprecation metrics.
	/// </summary>
	/// <value> Default is true. </value>
	public bool RecordDeprecationMetrics { get; set; } = true;

	/// <summary>
	/// Gets or sets the header name configuration for version checking.
	/// </summary>
	/// <value> A <see cref="VersionCheckHeaders" /> instance with default header names. </value>
	public VersionCheckHeaders Headers { get; set; } = new();

	/// <summary>
	/// Gets or sets the list of supported versions.
	/// </summary>
	/// <value>The current <see cref="SupportedVersions"/> value.</value>
	public string[]? SupportedVersions { get; set; }

	/// <summary>
	/// Gets or sets message types that bypass version checking.
	/// </summary>
	/// <value>
	/// Type names whose messages are passed on without a version check; <see langword="null"/> or empty
	/// bypasses nothing.
	/// </value>
	/// <remarks>
	/// An entry matches a message whose runtime type has that simple name or that
	/// full name (namespace and containing types included), compared ordinally. A derived type is not matched by its base type's
	/// name. The list is read when the middleware is created.
	/// </remarks>
	public string[]? BypassVersionCheckForTypes { get; set; }

	/// <summary>
	/// Declares how the version of a message type is read, without reflection.
	/// </summary>
	/// <typeparam name="TMessage"> The message type the reader applies to. </typeparam>
	/// <param name="read"> Returns the message's version, or <see langword="null" /> when it states none. </param>
	/// <returns> This instance, so declarations can be chained. </returns>
	/// <remarks>
	/// <para>
	/// Use this for a message type that states its version in a property and neither implements
	/// <see cref="IVersionedMessage" /> nor carries a
	/// <see cref="Excalibur.Dispatch.Middleware.Versioning.ContractVersionAttribute" />. Without a declared reader the
	/// middleware looks for a public property named <c>Version</c> or <c>ContractVersion</c> by reflection. That
	/// lookup depends on property metadata which a trimmed or Native AOT publish does not keep for a message type,
	/// so on such a host it can find nothing and the message is then treated as carrying no version. A declared
	/// reader is ordinary compiled code and works on every host.
	/// </para>
	/// <para>
	/// A reader is matched on the exact runtime type of the message; it is not applied to derived types. Declaring a
	/// reader twice for one type replaces the earlier one. The version sources are consulted in this order: the
	/// version header, <see cref="IVersionedMessage" />, the attribute, the declared reader, and last the property
	/// lookup. Declare readers while configuring options; the set is not safe to change once messages are flowing.
	/// </para>
	/// </remarks>
	/// <exception cref="ArgumentNullException"> <paramref name="read" /> is <see langword="null" />. </exception>
	public ContractVersionCheckOptions ReadVersionFrom<TMessage>(Func<TMessage, string?> read)
		where TMessage : class, IDispatchMessage
	{
		ArgumentNullException.ThrowIfNull(read);

		(_versionReaders ??= [])[typeof(TMessage)] = message => read((TMessage)message);
		return this;
	}

	/// <summary>
	/// Reads the version through the reader declared for the message's exact runtime type.
	/// </summary>
	/// <returns> The declared version, or <see langword="null" /> when no reader is declared for the type. </returns>
	internal string? ReadDeclaredVersion(IDispatchMessage message) =>
		_versionReaders is not null && _versionReaders.TryGetValue(message.GetType(), out var read)
			? read(message)
			: null;
}
