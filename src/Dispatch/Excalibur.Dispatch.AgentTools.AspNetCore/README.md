# Excalibur.Dispatch.AgentTools.AspNetCore

ASP.NET Core caller resolution for [Excalibur.Dispatch.AgentTools](https://www.nuget.org/packages/Excalibur.Dispatch.AgentTools).

Every agent tool call needs a caller: the party whose rights the call runs with. In a web application that is the
user of the HTTP request that is invoking the tool. This package states that in one line.

## Install

```bash
dotnet add package Excalibur.Dispatch.AgentTools.AspNetCore
```

## Use

```csharp
builder.Services.AddHttpContextAccessor();

builder.Services.AddDispatch(dispatch =>
{
    dispatch.AddDiscoveredHandlers();
    dispatch.UseAuthorization();
    dispatch.AddAgentTools(tools =>
    {
        tools.AddDiscoveredTools();
        tools.UseJsonTypeInfoResolver(AppJson.Default);
        tools.UseHttpContextCaller();
    });
});
```

## Behaviour

- The user is read from `IHttpContextAccessor` **each time a tool is invoked**. An agent built during one request
  and used again during another runs each call as the user of the request in progress.
- Nothing is read from the service provider a host attaches when the agent is built: that provider belongs to
  whichever request built the agent.
- No HTTP request in progress, no registered accessor, or a user that is not authenticated: the call ends as
  `unauthenticated` and nothing is dispatched.
- The tenant is not set by this resolver. With the tenant middleware in the pipeline, the tenant comes from the
  user's `tenant_id` or `tid` claim.

For a background worker, a function or a test, state the caller with the delegate overload of
`UseCallerResolver` in the core package instead.

## License

See the repository licence files.
