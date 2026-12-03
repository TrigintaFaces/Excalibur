---
title: "DISP002 — Missing [AutoRegister] attribute (retired)"
description: "This diagnostic is retired and no longer reported."
---

# DISP002: Missing AutoRegister Attribute (retired)

This diagnostic is no longer reported. It suggested adding `[AutoRegister]` to every handler so the source generator would discover it, but the generator registers every closed handler class without that attribute, so the advice was wrong. A handler the generator genuinely cannot register is reported by [DISP001](./DISP001.md). Remove any `NoWarn` or `#pragma` entry for DISP002; it has no effect.
