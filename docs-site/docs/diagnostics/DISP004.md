---
title: "DISP004 — Optimization hint (retired)"
description: "This diagnostic is retired and no longer reported."
---

# DISP004: Optimization Hint (retired)

This diagnostic is no longer reported. Its sealing suggestion duplicated [DISP005](./DISP005.md), which reports every unsealed concrete handler, and its suggestion to return `ValueTask<T>` from `HandleAsync` could not be followed, because the handler interface fixes that return type. Remove any `NoWarn` or `#pragma` entry for DISP004; it has no effect.
