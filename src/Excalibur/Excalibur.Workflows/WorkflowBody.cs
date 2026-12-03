// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Workflows;

/// <summary>
/// A durable workflow body: ordinary async logic whose only legal source of non-determinism is the
/// supplied <see cref="IWorkflowContext"/>. The engine drives the body under deterministic replay.
/// </summary>
/// <typeparam name="TInput">The workflow input type. A resumed instance reads its journaled input back as this type.</typeparam>
/// <typeparam name="TResult">The workflow result type.</typeparam>
/// <param name="context">The determinism boundary for this workflow instance.</param>
/// <param name="input">The workflow input supplied at start.</param>
/// <param name="cancellationToken">A token to observe for cancellation.</param>
/// <returns>The workflow result.</returns>
public delegate ValueTask<TResult> WorkflowBody<in TInput, TResult>(
    IWorkflowContext context,
    TInput input,
    CancellationToken cancellationToken);

/// <summary>The type-erased form of a registered <see cref="WorkflowBody{TInput, TResult}"/>.</summary>
internal delegate ValueTask<object?> ErasedWorkflowBody(
    IWorkflowContext context,
    object input,
    CancellationToken cancellationToken);
