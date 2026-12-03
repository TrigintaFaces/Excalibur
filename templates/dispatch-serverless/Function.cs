#if (UseAzure)
using System.Net;
using System.Text.Json;

using Company.DispatchServerless.Messages;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Messaging;

using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging;

namespace Company.DispatchServerless;

/// <summary>
/// HTTP-triggered Azure Function demonstrating Dispatch messaging.
/// </summary>
public sealed class Function
{
    private readonly IDispatcher _dispatcher;
    private readonly ILogger<Function> _logger;

    public Function(IDispatcher dispatcher, ILogger<Function> logger)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    [Function("ProcessOrder")]
    public async Task<HttpResponseData> ProcessOrderAsync(
        [HttpTrigger(AuthorizationLevel.Function, "post", Route = "orders")] HttpRequestData req,
        CancellationToken cancellationToken)
    {
        _logger.LogInformation("Processing order request");

        var request = await JsonSerializer.DeserializeAsync(req.Body, ServerlessJsonContext.Default.CreateOrderAction, cancellationToken)
            .ConfigureAwait(false);
        if (request is null)
        {
            return await RespondAsync(req, HttpStatusCode.BadRequest,
                JsonSerializer.Serialize(new ErrorResponse("Invalid order data"), ServerlessJsonContext.Default.ErrorResponse)).ConfigureAwait(false);
        }

        var context = DispatchContextInitializer.CreateDefaultContext();
        var result = await _dispatcher.DispatchAsync(request, context, cancellationToken).ConfigureAwait(false);

        _logger.LogInformation("Order {OrderId} dispatched", request.OrderId);

        if (!result.Succeeded)
        {
            var status = result.ProblemDetails?.Status is int statusCode && statusCode is >= 400 and <= 599 ? statusCode : 500;
            return await RespondAsync(req, (HttpStatusCode)status,
                JsonSerializer.Serialize(new ErrorResponse("Order dispatch failed"), ServerlessJsonContext.Default.ErrorResponse)).ConfigureAwait(false);
        }

        return await RespondAsync(
            req,
            result.Disposition == MessageDisposition.AcceptedForBackgroundExecution ? HttpStatusCode.Accepted : HttpStatusCode.OK,
            JsonSerializer.Serialize(new OrderDispatchedResponse(request.OrderId, result.Disposition.ToString()),
                ServerlessJsonContext.Default.OrderDispatchedResponse)).ConfigureAwait(false);
    }

    private static async Task<HttpResponseData> RespondAsync(HttpRequestData req, HttpStatusCode status, string json)
    {
        var response = req.CreateResponse(status);
        response.Headers.Add("Content-Type", "application/json");
        await response.WriteStringAsync(json).ConfigureAwait(false);
        return response;
    }
}
#elif (UseAws)
using System.Text.Json;
using System.Text.Json.Serialization;

using Amazon.Lambda.APIGatewayEvents;
using Amazon.Lambda.Core;

using Company.DispatchServerless.Messages;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Messaging;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Company.DispatchServerless;

/// <summary>
/// AWS Lambda function demonstrating Dispatch messaging. Program.cs binds it to the Lambda runtime.
/// </summary>
public sealed class Function
{
    // Time kept back from the invocation budget so the function can still write its response
    // after a cancelled dispatch, instead of being killed by Lambda mid-response.
    private static readonly TimeSpan ResponseReserve = TimeSpan.FromMilliseconds(500);

    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<Function> _logger;

    public Function()
    {
        _serviceProvider = Startup.ServiceProvider;
        _logger = _serviceProvider.GetRequiredService<ILogger<Function>>();
    }

    public async Task<APIGatewayProxyResponse> ProcessOrderAsync(
        APIGatewayProxyRequest request,
        ILambdaContext lambdaContext)
    {
        _logger.LogInformation("Processing order, RequestId: {RequestId}", lambdaContext.AwsRequestId);

        var orderAction = string.IsNullOrEmpty(request.Body)
            ? null
            : JsonSerializer.Deserialize(request.Body, ServerlessJsonContext.Default.CreateOrderAction);

        if (orderAction is null)
        {
            return Respond(400, JsonSerializer.Serialize(new ErrorResponse("Invalid order data"), ServerlessJsonContext.Default.ErrorResponse));
        }

        // Cancel the dispatch before Lambda's own deadline, so handlers observe cancellation
        // rather than being frozen mid-work when the invocation times out.
        var budget = lambdaContext.RemainingTime - ResponseReserve;
        using var cancellation = new CancellationTokenSource(budget > TimeSpan.Zero ? budget : TimeSpan.Zero);

        await using var scope = _serviceProvider.CreateAsyncScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IDispatcher>();
        var context = DispatchContextInitializer.CreateDefaultContext();

        var result = await dispatcher.DispatchAsync(orderAction, context, cancellation.Token).ConfigureAwait(false);

        _logger.LogInformation("Order {OrderId} dispatched", orderAction.OrderId);

        if (!result.Succeeded)
        {
            return Respond(
                result.ProblemDetails?.Status is int statusCode && statusCode is >= 400 and <= 599 ? statusCode : 500,
                JsonSerializer.Serialize(new ErrorResponse("Order dispatch failed"), ServerlessJsonContext.Default.ErrorResponse));
        }

        return Respond(
            result.Disposition == MessageDisposition.AcceptedForBackgroundExecution ? 202 : 200,
            JsonSerializer.Serialize(new OrderDispatchedResponse(orderAction.OrderId, result.Disposition.ToString()),
                ServerlessJsonContext.Default.OrderDispatchedResponse));
    }

    private static APIGatewayProxyResponse Respond(int statusCode, string body) => new()
    {
        StatusCode = statusCode,
        Body = body,
        Headers = new Dictionary<string, string> { ["Content-Type"] = "application/json" },
    };
}

/// <summary>
/// Source-generated metadata for the Lambda event envelope, used by the Lambda runtime serializer.
/// </summary>
[JsonSerializable(typeof(APIGatewayProxyRequest))]
[JsonSerializable(typeof(APIGatewayProxyResponse))]
public sealed partial class LambdaJsonContext : JsonSerializerContext;
#else
using System.Net;
using System.Text.Json;

using Company.DispatchServerless.Messages;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Messaging;

using Google.Cloud.Functions.Framework;

using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Company.DispatchServerless;

/// <summary>
/// HTTP-triggered Google Cloud Function demonstrating Dispatch messaging.
/// </summary>
public sealed class Function : IHttpFunction
{
    private readonly IDispatcher _dispatcher;
    private readonly ILogger<Function> _logger;

    public Function(IDispatcher dispatcher, ILogger<Function> logger)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task HandleAsync(HttpContext httpContext)
    {
        var request = httpContext.Request;
        var response = httpContext.Response;
        var cancellationToken = httpContext.RequestAborted;

        _logger.LogInformation("Processing order request: {Method} {Path}", request.Method, request.Path);

        if (request.Method != HttpMethods.Post)
        {
            response.StatusCode = (int)HttpStatusCode.MethodNotAllowed;
            await response.WriteAsJsonAsync(new ErrorResponse("POST method required"), ServerlessJsonContext.Default.ErrorResponse, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        var orderAction = await JsonSerializer.DeserializeAsync(request.Body, ServerlessJsonContext.Default.CreateOrderAction, cancellationToken)
            .ConfigureAwait(false);

        if (orderAction is null)
        {
            response.StatusCode = (int)HttpStatusCode.BadRequest;
            await response.WriteAsJsonAsync(new ErrorResponse("Invalid order data"), ServerlessJsonContext.Default.ErrorResponse, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        var dispatchContext = DispatchContextInitializer.CreateDefaultContext();
        var result = await _dispatcher.DispatchAsync(orderAction, dispatchContext, cancellationToken).ConfigureAwait(false);

        _logger.LogInformation("Order {OrderId} dispatched", orderAction.OrderId);

        if (!result.Succeeded)
        {
            response.StatusCode = result.ProblemDetails?.Status is int statusCode && statusCode is >= 400 and <= 599 ? statusCode : 500;
            await response.WriteAsJsonAsync(new ErrorResponse("Order dispatch failed"), ServerlessJsonContext.Default.ErrorResponse, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        response.StatusCode = result.Disposition == MessageDisposition.AcceptedForBackgroundExecution
            ? (int)HttpStatusCode.Accepted : (int)HttpStatusCode.OK;
        await response.WriteAsJsonAsync(
            new OrderDispatchedResponse(orderAction.OrderId, result.Disposition.ToString()),
            ServerlessJsonContext.Default.OrderDispatchedResponse,
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }
}
#endif
