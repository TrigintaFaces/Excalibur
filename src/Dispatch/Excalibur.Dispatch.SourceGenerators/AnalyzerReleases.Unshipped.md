; Unshipped analyzer release
; https://github.com/dotnet/roslyn/blob/main/docs/Adding%20Optional%20Analyzer%20Diagnostics.md

### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|-------
SAGA002 | Excalibur.Saga.Generators | Error | Attribute-declared saga steps cannot be executed (not partial, or not a SagaBase saga)
SAGA003 | Excalibur.Saga.Generators | Error | Compensation names a step the saga does not declare
SAGA004 | Excalibur.Saga.Generators | Error | Saga step or compensation declared more than once
SAGA005 | Excalibur.Saga.Generators | Error | Saga step or compensation method has an unsupported signature
SAGA006 | Excalibur.Saga.Generators | Error | Step compensation is declared by attribute and also registered
