// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Dispatch.Tests.Harnesses.TypedDispatch.Contracts;

/// <summary>A query declared in a contracts library that has no handler and no source generator.</summary>
public sealed class GetAnswer : IDispatchAction<int>;

/// <summary>A command declared in the contracts library.</summary>
public sealed class Ping : IDispatchAction;

/// <summary>An event declared in the contracts library.</summary>
public sealed class Happened : IDispatchEvent;

/// <summary>A query whose handler depends on a scoped service, so it is resolved from a DI scope.</summary>
public sealed class ScopedQuery : IDispatchAction<int>;

/// <summary>A command whose handler depends on a scoped service.</summary>
public sealed class ScopedCommand : IDispatchAction;

/// <summary>A query wrapped by a typed dispatch behaviour.</summary>
public sealed class WrappedQuery : IDispatchAction<int>;
