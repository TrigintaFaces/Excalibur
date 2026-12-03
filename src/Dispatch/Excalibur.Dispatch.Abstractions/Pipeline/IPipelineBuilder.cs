// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using System.Diagnostics.CodeAnalysis;

namespace Excalibur.Dispatch;

/// <summary>
/// Fluent builder for configuring message processing pipelines.
/// </summary>
public interface IPipelineBuilder
{
	/// <summary>
	/// Gets the name of this pipeline builder.
	/// </summary>
	/// <value> The name assigned to the pipeline builder. </value>
	string Name { get; }

	/// <summary>
	/// Adds middleware of the specified type to the pipeline.
	/// </summary>
	/// <typeparam name="TMiddleware">
	/// The middleware type. Its public constructors are preserved under trimming so the pipeline can
	/// activate it and inspect its dependencies.
	/// </typeparam>
	/// <returns> The pipeline builder for method chaining. </returns>
	IPipelineBuilder Use<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TMiddleware>()
		where TMiddleware : IDispatchMiddleware;

	/// <summary>
	/// Adds middleware using a factory function to the pipeline.
	/// </summary>
	/// <param name="middlewareFactory"> The middleware factory function. </param>
	/// <returns> The pipeline builder for method chaining. </returns>
	IPipelineBuilder Use(Func<IServiceProvider, IDispatchMiddleware> middlewareFactory);

	/// <summary>
	/// Adds middleware of the specified type at a specific stage in the pipeline.
	/// </summary>
	/// <typeparam name="TMiddleware">
	/// The middleware type. Its public constructors are preserved under trimming so the pipeline can
	/// activate it and inspect its dependencies.
	/// </typeparam>
	/// <param name="stage"> The stage where the middleware should be inserted. </param>
	/// <returns> The pipeline builder for method chaining. </returns>
	IPipelineBuilder UseAt<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TMiddleware>(
		DispatchMiddlewareStage stage)
		where TMiddleware : IDispatchMiddleware;

	/// <summary>
	/// Conditionally adds middleware of the specified type to the pipeline.
	/// </summary>
	/// <typeparam name="TMiddleware">
	/// The middleware type. Its public constructors are preserved under trimming so the pipeline can
	/// activate it and inspect its dependencies.
	/// </typeparam>
	/// <param name="condition"> The condition function that determines if middleware should be added. </param>
	/// <returns> The pipeline builder for method chaining. </returns>
	IPipelineBuilder UseWhen<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TMiddleware>(
		Func<IServiceProvider, bool> condition)
		where TMiddleware : IDispatchMiddleware;

	/// <summary>
	/// Configures which message kinds this pipeline should process.
	/// </summary>
	/// <param name="messageKinds"> The message kinds to process. </param>
	/// <returns> The pipeline builder for method chaining. </returns>
	IPipelineBuilder ForMessageKinds(MessageKinds messageKinds);

	/// <summary>
	/// Uses a named pipeline profile with predefined middleware configuration.
	/// </summary>
	/// <param name="profileName"> The name of the profile to use. </param>
	/// <returns> The pipeline builder for method chaining. </returns>
	/// <remarks>
	/// <strong>Applying a profile REPLACES the middleware added to this pipeline so far; it does not add
	/// to it.</strong> A profile states what the pipeline IS, which is what lets a profile declaring an
	/// empty middleware list mean "this pipeline seats nothing" rather than "this profile contributes
	/// nothing". Middleware added before this call is discarded, with no exception and no log.
	/// <para>
	/// The consequence is ordering, and it is reachable from ordinary registration. Two configurations of
	/// the same pipeline name both run, in the order they were registered, so a profile applied by the
	/// second one erases what the first one added. Add your own middleware AFTER any registration that
	/// applies a profile to the same pipeline, or give your pipeline a name of its own.
	/// </para>
	/// </remarks>
	IPipelineBuilder UseProfile(string profileName);

	/// <summary>
	/// Uses a pipeline profile with predefined middleware configuration.
	/// </summary>
	/// <param name="profile"> The profile to use. </param>
	/// <returns> The pipeline builder for method chaining. </returns>
	/// <remarks>
	/// <strong>Applying a profile REPLACES the middleware added to this pipeline so far; it does not add
	/// to it.</strong> A profile states what the pipeline IS, which is what lets a profile declaring an
	/// empty middleware list mean "this pipeline seats nothing" rather than "this profile contributes
	/// nothing". Middleware added before this call is discarded, with no exception and no log.
	/// <para>
	/// The consequence is ordering, and it is reachable from ordinary registration. Two configurations of
	/// the same pipeline name both run, in the order they were registered, so a profile applied by the
	/// second one erases what the first one added. Add your own middleware AFTER any registration that
	/// applies a profile to the same pipeline, or give your pipeline a name of its own.
	/// </para>
	/// </remarks>
	IPipelineBuilder UseProfile(IPipelineProfile profile);

	/// <summary>
	/// Clears all configured middleware from the pipeline.
	/// </summary>
	/// <returns> The pipeline builder for method chaining. </returns>
	IPipelineBuilder Clear();

	/// <summary>
	/// Builds the configured pipeline.
	/// </summary>
	/// <returns> The built dispatch pipeline. </returns>
	IDispatchPipeline Build();
}
