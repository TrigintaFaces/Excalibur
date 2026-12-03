// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Validation;

using Grpc.Core;

namespace Excalibur.Dispatch.Hosting.Grpc.Tests;

[Trait("Category", "Unit")]
[Trait("Component", "Platform")]
public sealed class DispatchGrpcResultMapperShould
{
	[Theory]
	[InlineData(400, StatusCode.InvalidArgument)]
	[InlineData(401, StatusCode.Unauthenticated)]
	[InlineData(403, StatusCode.PermissionDenied)]
	[InlineData(404, StatusCode.NotFound)]
	[InlineData(409, StatusCode.Aborted)]
	[InlineData(412, StatusCode.FailedPrecondition)]
	[InlineData(429, StatusCode.ResourceExhausted)]
	[InlineData(499, StatusCode.Cancelled)]
	[InlineData(501, StatusCode.Unimplemented)]
	[InlineData(503, StatusCode.Unavailable)]
	[InlineData(504, StatusCode.DeadlineExceeded)]
	[InlineData(500, StatusCode.Internal)]
	[InlineData(502, StatusCode.Internal)]
	[InlineData(418, StatusCode.Unknown)]
	public void MapAProblemStatusToTheGrpcCodeWithTheSameMeaning(int status, StatusCode expected)
	{
		var result = MessageResult.Failed(new MessageProblemDetails { Status = status, Title = "t", Detail = "the detail" });

		var mapped = DispatchGrpcResultMapper.ToRpcException(result);

		mapped.StatusCode.ShouldBe(expected);
		mapped.Status.Detail.ShouldBe("the detail");
	}

	[Fact]
	public void PreferAuthorizationThenValidationOverProblemDetails()
	{
		var problem = new MessageProblemDetails { Status = 404, Detail = "missing" };

		DispatchGrpcResultMapper.ToRpcException(MessageResult.Failed(problem, InvalidValidation(), Denied()))
			.StatusCode.ShouldBe(StatusCode.PermissionDenied);
		DispatchGrpcResultMapper.ToRpcException(MessageResult.Failed(problem, InvalidValidation(), authorizationResult: null))
			.StatusCode.ShouldBe(StatusCode.InvalidArgument);
		DispatchGrpcResultMapper.ToRpcException(MessageResult.Failed(problem, validationResult: null, authorizationResult: null))
			.StatusCode.ShouldBe(StatusCode.NotFound);
	}

	[Fact]
	public void FallBackToInternalForAFailureWithNoClassification()
	{
		var mapped = DispatchGrpcResultMapper.ToRpcException(MessageResult.Failed("boom"));

		mapped.StatusCode.ShouldBe(StatusCode.Internal);
		mapped.Status.Detail.ShouldBe("boom");
	}

	[Fact]
	public void MapAStatusCarryingExceptionWithoutDisclosingItsMessage()
	{
		var exception = new InvalidOperationException("internal detail for the operator");

		var mapped = DispatchGrpcResultMapper.ToRpcException(exception, 404);

		mapped.StatusCode.ShouldBe(StatusCode.NotFound);
		mapped.Status.Detail.ShouldNotContain("internal detail");
	}

	private static IValidationResult InvalidValidation() => new Validation(false);

	private static IAuthorizationResult Denied() => new Authorization();

	private sealed record Validation(bool IsValid) : IValidationResult
	{
		public IReadOnlyCollection<object> Errors { get; } = [];
	}

	private sealed class Authorization : IAuthorizationResult
	{
		public string? FailureMessage => "denied";

		public bool IsAuthorized => false;
	}
}
