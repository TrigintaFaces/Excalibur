# Excalibur.A3.Governance

IAM governance implementations: role management, access reviews, separation of duties, and provisioning workflows.

Depends on `Excalibur.A3.Core` for store infrastructure and `Excalibur.A3.Governance.Abstractions` for interfaces.

## Separation of duties: where it is enforced

Separation of duties is enforced at one point, the grant write. `AddSeparationOfDuties()` decorates the `IGrantStore` registered at that moment, so every `SaveGrantAsync` -- a grant command, provisioning completion, or a direct administrative call on the store -- evaluates the proposed grant with `ISoDEvaluator` and refuses it with `SoDViolationException`, writing nothing, when a conflict is at or above `SoDOptions.MinimumEnforcementSeverity`. Conflicts below the threshold are allowed. The preventive middleware rejects a grant command earlier through the same evaluator and the same threshold, so the two cannot disagree; provisioning completion marks the request `Failed` when the write is refused. `SoDOptions.EnablePreventiveEnforcement = false` turns off both.

Activity-group grants are checked the same way: `IActivityGroupGrantStore.InsertActivityGroupGrantAsync` is refused with `SoDViolationException`, and an atomic replacement (`IActivityGroupGrantReplacement`) is refused whole, writing nothing, when it would leave a user holding both sides of a policy pair. Each user's entries are evaluated together with the grants the user keeps (the activity-group grants being replaced are left out), so two entries of one snapshot that conflict with each other refuse it.

Register the grant store and the activity-group grant store before `AddSeparationOfDuties()`. A store registered afterwards would replace the decorated one, so the host refuses to start in that configuration.

## License

This project is multi-licensed under:
- [Excalibur License 1.1](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-EXCALIBUR.txt)
- [AGPL-3.0-or-later](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-AGPL-3.0.txt)
- [SSPL-1.0](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-SSPL-1.0.txt)

See [LICENSE](https://github.com/TrigintaFaces/Excalibur/blob/main/LICENSE) for details.
