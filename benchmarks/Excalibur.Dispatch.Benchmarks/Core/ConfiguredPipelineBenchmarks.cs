// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using BenchmarkDotNet.Attributes;

using Excalibur.Dispatch.Configuration;
using Excalibur.Dispatch.Messaging;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Benchmarks.Core;

/// <summary>
/// Measures the public configured pipeline, not the main dispatcher's middleware invoker.
/// Results include applicability lookup and execution, with preallocated messages and results.
/// Cold composition is reported separately from steady-state execution.
/// Factory registrations intentionally include per-dispatch scope and middleware creation costs.
/// Alternating terminals measures an equal mix of cached-first and uncached-second bindings.
/// </summary>
[MemoryDiagnoser]
public class ConfiguredPipelineBenchmarks
{
    private readonly IDispatchMessage _message = new Message();
    private readonly IMessageContext _context = new MessageContext();
    private readonly IMessageResult _result = MessageResult.Success();
    private ServiceProvider _services = null!;
    private IDispatchPipeline _pipeline = null!;
    private DispatchRequestDelegate _first = null!;
    private DispatchRequestDelegate _second = null!;
    private bool _alternate;

    [Params(0, 1, 3, 10)]
    public int MiddlewareCount { get; set; }

    [Params(false, true)]
    public bool FactoryMiddleware { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        var services = new ServiceCollection();
        services.AddSingleton<PassThrough>();
        services.AddDispatch();
        _services = services.BuildServiceProvider();
        _first = (_, _, _) => ValueTask.FromResult(_result);
        _second = (_, _, _) => ValueTask.FromResult(_result);
        if (ReferenceEquals(_first, _second))
        {
            throw new InvalidOperationException("The alternating-terminal control requires distinct delegates.");
        }
        _pipeline = CreatePipeline();
        // Bind the first terminal before measuring either steady-state case.
        var result = _pipeline.ExecuteAsync(_message, _context, _first, CancellationToken.None).GetAwaiter().GetResult();
        if (!ReferenceEquals(result, _result))
        {
            throw new InvalidOperationException("The configured pipeline did not return the terminal result.");
        }
    }

    [GlobalCleanup]
    public void Cleanup() => _services.Dispose();

    [Benchmark(Baseline = true)]
    public ValueTask<IMessageResult> StableTerminal() =>
        _pipeline.ExecuteAsync(_message, _context, _first, CancellationToken.None);

    [Benchmark]
    public ValueTask<IMessageResult> AlternatingTerminals()
    {
        _alternate = !_alternate;
        return _pipeline.ExecuteAsync(_message, _context, _alternate ? _first : _second, CancellationToken.None);
    }

    [Benchmark]
    public ValueTask<IMessageResult> ComposeAndExecute() =>
        CreatePipeline().ExecuteAsync(_message, _context, _first, CancellationToken.None);

    private IDispatchPipeline CreatePipeline()
    {
        var builder = new PipelineBuilder("configured-pipeline-benchmark", _services);
        for (var index = 0; index < MiddlewareCount; index++)
        {
            if (FactoryMiddleware)
            {
                builder.Use(static _ => new PassThrough());
            }
            else
            {
                builder.Use<PassThrough>();
            }
        }

        return builder.Build();
    }

    private sealed record Message : IDispatchAction;

    private sealed class PassThrough : IDispatchMiddleware
    {
        public DispatchMiddlewareStage? Stage => DispatchMiddlewareStage.PreProcessing;

        public ValueTask<IMessageResult> InvokeAsync(IDispatchMessage message, IMessageContext context,
            DispatchRequestDelegate nextDelegate, CancellationToken cancellationToken) =>
            nextDelegate(message, context, cancellationToken);
    }
}
