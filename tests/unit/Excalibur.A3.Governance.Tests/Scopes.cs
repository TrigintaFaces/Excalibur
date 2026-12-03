// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.A3.Authorization;

namespace Excalibur.A3.Governance.Tests;

/// <summary>
/// The scope factory a container hands out when the only grant store it holds is the given one: what the
/// governance singletons resolve their grant store through.
/// </summary>
internal static class Scopes
{
	public static IServiceScopeFactory Over(IGrantStore grantStore) =>
		new ServiceCollection().AddSingleton(grantStore).BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
}
