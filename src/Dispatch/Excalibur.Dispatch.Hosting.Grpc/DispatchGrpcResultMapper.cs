// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Validation;

using Grpc.Core;

using ValidationException = Excalibur.Dispatch.Exceptions.ValidationException;

namespace Excalibur.Dispatch.Hosting.Grpc;

/// <summary>
/// Turns a failed dispatch result into the gRPC status a client receives.
/// </summary>
/// <remarks>
/// The order is the HTTP mapping's order, so one handler gives the same verdict over both endpoints:
/// authorization, then validation, then problem details carrying a status, then a generic failure.
/// </remarks>
internal static class DispatchGrpcResultMapper
{
	internal static RpcException ToRpcException(IMessageResult result)
	{
		if (result.AuthorizationResult is IAuthorizationResult { IsAuthorized: false } denied)
		{
			return new RpcException(new Status(
				StatusCode.PermissionDenied,
				denied.FailureMessage ?? result.ErrorMessage ?? "The request is not authorized."));
		}

		if (result.ValidationResult is IValidationResult { IsValid: false })
		{
			return new RpcException(new Status(
				StatusCode.InvalidArgument,
				result.ProblemDetails?.Detail ?? result.ErrorMessage ?? "The request failed validation."));
		}

		if (result.ProblemDetails is { Status: int status } problem)
		{
			var detail = string.IsNullOrEmpty(problem.Detail) ? problem.Title : problem.Detail;
			return new RpcException(new Status(FromHttpStatus(status), detail ?? string.Empty));
		}

		return new RpcException(new Status(StatusCode.Internal, result.ErrorMessage ?? "Failed to process the request."));
	}

	/// <summary>
	/// Turns an exception that carries an HTTP status (a <c>DispatchException</c>, an <c>ApiException</c>,
	/// or one with a status in its data) into the gRPC status with the same meaning.
	/// </summary>
	/// <remarks>
	/// The message is the one the HTTP endpoints return outside Development: the exception's own text is
	/// not disclosed, because it is written for the operator, not the caller.
	/// </remarks>
	internal static RpcException ToRpcException(Exception exception, int status) =>
		new(new Status(
			FromHttpStatus(status),
			exception is ValidationException ? "One or more validation errors occurred." : "The request could not be completed."));

	/// <summary>
	/// Maps an HTTP status to the gRPC code with the same meaning (the inverse of the gRPC-to-HTTP
	/// table that gRPC JSON transcoding and Google's API design guide use).
	/// </summary>
	internal static StatusCode FromHttpStatus(int status) => status switch
	{
		400 => StatusCode.InvalidArgument,
		401 => StatusCode.Unauthenticated,
		403 => StatusCode.PermissionDenied,
		404 => StatusCode.NotFound,
		409 => StatusCode.Aborted,
		412 => StatusCode.FailedPrecondition,
		429 => StatusCode.ResourceExhausted,
		499 => StatusCode.Cancelled,
		501 => StatusCode.Unimplemented,
		503 => StatusCode.Unavailable,
		504 => StatusCode.DeadlineExceeded,
		>= 500 => StatusCode.Internal,
		_ => StatusCode.Unknown,
	};
}
