// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Runtime.CompilerServices;

using Excalibur.Dispatch.Delivery.Handlers;

namespace Excalibur.Dispatch.Testing.Tests;

/// <summary>
/// Registers the result contracts this assembly's handler fixtures need, before any test runs.
/// </summary>
/// <remarks>
/// <para>
/// WHY AN ASSEMBLY-LEVEL INITIALIZER RATHER THAN A TEST CONSTRUCTOR. The handler fixtures live in
/// <c>HandlerTestHarnessShould</c>, but the source generator registers discovered handlers for the whole
/// ASSEMBLY, so every harness built anywhere in it validates every registered handler. The nine arms that
/// failed before this file existed were in the SIBLING class <c>DispatchTestHarnessShould</c> and had
/// nothing to do with result contracts — they simply built a provider in an assembly where one fixture's
/// contract was unregistered. A per-class constructor call therefore fixes the class that declares the
/// fixture and leaves every sibling to fail on test-ordering luck.
/// </para>
/// <para>
/// WHY A RESULT CONTRACT IS NEEDED AT ALL, when the fixtures already implement <c>IInvocableHandler</c>:
/// the escape hatch covers INVOCATION and not the RESULT. A handler with a result type needs both — an
/// invoker the generator could not emit for a private nested type, AND a compiled factory for the result
/// type. Implementing <c>IInvocableHandler</c> alone moves the failure from "no compiled invoker" to
/// "requires a compiled result contract", which is a different message for the same underlying cause:
/// generated code cannot name a type private to another type.
/// </para>
/// <para>
/// This mirrors what the generator itself emits for an assembly whose result types it CAN name — a module
/// initializer calling <c>ResultFactoryRegistry.RegisterFactory&lt;T&gt;()</c> — so the fixtures are
/// reached by the same mechanism as production code rather than by a test-only special case.
/// </para>
/// </remarks>
internal static class ResultContractInitializer
{
	[ModuleInitializer]
	internal static void Initialize() =>
		// TestResultHandler returns string. Registered unconditionally: the registry is idempotent and
		// process-wide, and this must hold before the first harness in the assembly builds a provider.
		ResultFactoryRegistry.RegisterFactory<string>();
}
