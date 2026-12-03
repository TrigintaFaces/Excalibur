// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Compliance;

namespace Excalibur.EventSourcing.Erasure;

/// <summary>
/// Answers the pre-flight coverage question from the SAME computation the erasure result uses.
/// </summary>
/// <remarks>
/// It holds the service provider rather than the registry because the answer depends on the registered
/// CONTRIBUTORS as well as the registered projections -- a consumer who declares coverage of projections
/// takes the responsibility on, and the framework then reports nothing. Resolving at call time rather
/// than at construction matters for the same reason it does in the contributor: registration order is
/// not knowable here.
/// </remarks>
internal sealed class ErasureCoveragePreflight : IErasureCoveragePreflight
{
	private readonly IServiceProvider _serviceProvider;

	/// <summary>
	/// Initializes a new instance of the <see cref="ErasureCoveragePreflight"/> class.
	/// </summary>
	/// <param name="serviceProvider">Resolves the projection registry and the registered contributors.</param>
	public ErasureCoveragePreflight(IServiceProvider serviceProvider) =>
		_serviceProvider = serviceProvider ?? throw new ArgumentNullException(nameof(serviceProvider));

	/// <inheritdoc />
	public IReadOnlyList<string> GetUncoveredProjections(ErasureScope scope) =>
		ProjectionErasureCoverage.Unreached(_serviceProvider, scope);
}
