; Unshipped analyzer release
; https://github.com/dotnet/roslyn/blob/main/docs/Adding%20Optional%20Analyzer%20Diagnostics.md

### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|-------
ATOOL001 | Excalibur.Dispatch.AgentTools | Error | An agent tool must be a dispatch action
ATOOL002 | Excalibur.Dispatch.AgentTools | Error | An agent tool name is not valid
ATOOL003 | Excalibur.Dispatch.AgentTools | Error | Two agent tools share a name
ATOOL004 | Excalibur.Dispatch.AgentTools | Error | An agent tool type cannot be registered
ATOOL005 | Excalibur.Dispatch.AgentTools | Error | An agent tool has no description
ATOOL006 | Excalibur.Dispatch.AgentTools | Warning | An agent tool argument has no description
ATOOL010 | Excalibur.Dispatch.AgentTools | Error | An agent tool has a member with no contract
ATOOL011 | Excalibur.Dispatch.AgentTools | Error | An agent tool uses a custom JSON converter
ATOOL012 | Excalibur.Dispatch.AgentTools | Error | An agent tool uses a polymorphic type
ATOOL013 | Excalibur.Dispatch.AgentTools | Error | An agent tool uses a dictionary whose keys are not strings
ATOOL014 | Excalibur.Dispatch.AgentTools | Error | An agent tool uses a recursive type
ATOOL015 | Excalibur.Dispatch.AgentTools | Error | An agent tool accepts unknown arguments
ATOOL020 | Excalibur.Dispatch.AgentTools | Warning | An agent tool type is not in a JSON context in this project
ATOOL021 | Excalibur.Dispatch.AgentTools | Error | An agent tool type is not in a JSON context
