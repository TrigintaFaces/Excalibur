# Excalibur.Dispatch.SourceGenerators.CodeFixes

Roslyn **code-fix providers** for the diagnostics bundled in `Excalibur.Dispatch`. This assembly ships
inside the `Excalibur.Dispatch` package (`analyzers/dotnet/cs`) and is not a package of its own.

| Diagnostic | Code-fix |
|------------|----------|
| `DISP007` | Rewrite `dispatch.AddHandlersFromAssembly(...)` or `dispatch.AddHandlersFromEntryAssembly()` to the source-generated `dispatch.AddDiscoveredHandlers()`, adding `using Excalibur.Dispatch.Configuration;` when it is missing. |

## License

This package is part of the Excalibur framework. See [LICENSE](https://github.com/TrigintaFaces/Excalibur/blob/main/LICENSE) for license details.
