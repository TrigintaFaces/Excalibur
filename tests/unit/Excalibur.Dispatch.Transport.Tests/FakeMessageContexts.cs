// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using FakeItEasy;

namespace Excalibur.Dispatch.Transport.Tests;

/// <summary>
/// A faked <see cref="IMessageContext" /> whose services resolve nothing. A bare fake's services return a fake object
/// for any type, which a bus resolving its payload protector would receive as a service of the wrong type.
/// </summary>
internal static class FakeMessageContexts
{
	public static IMessageContext Create()
	{
		var context = A.Fake<IMessageContext>();
		_ = A.CallTo(() => context.RequestServices).Returns(NoServices.Instance);
		return context;
	}

	private sealed class NoServices : IServiceProvider
	{
		public static readonly NoServices Instance = new();

		public object? GetService(Type serviceType) => null;
	}
}
