---
sidebar_position: 32
title: Legal Notices
description: Legal disclaimers and notices for the Excalibur framework
---

# Legal Notices

This section contains important legal information regarding the use of the Excalibur framework.

## Documents

| Document | Description |
|----------|-------------|
| [Compliance Disclaimer](./compliance-disclaimer.md) | Important disclaimers for compliance-assistance features |
| [Third-Party Licenses](./third-party-notices.md) | License terms of Excalibur's dependencies, and the three that are not standard open source |

## Quick Summary

:::warning Framework Provides Tools, Not Compliance

Excalibur provides **tools and functionality** to assist with building applications. The framework does **NOT** guarantee compliance with any law or regulation. Your compliance obligations remain your responsibility.
:::

### Key Points

1. **No Compliance Guarantee**: The framework assists with compliance workflows but does not ensure compliance
2. **Your Responsibility**: You must conduct independent compliance testing and validation
3. **Professional Review Required**: Engage qualified legal and compliance professionals
4. **No Legal Advice**: Use of this framework does not constitute legal advice

### Compliance-Assistance Features

The framework includes features that **may assist** with:

- Audit logging and event trails
- Event sourcing for immutable history
- Data protection workflows
- Encryption and security patterns

However, proper implementation, configuration, and independent validation remain **your responsibility**.

---

## License

The Excalibur framework is distributed under a [multi-license scheme](https://github.com/TrigintaFaces/Excalibur/blob/main/LICENSE). You may choose to use the software under any one of the following licenses:

- **Excalibur License 1.1** — source-available; grants broad use, copying, distribution and derivative works, with two restrictions: you may not resell the framework itself, and you may not offer it to others as a hosted or managed service
- **AGPL-3.0-or-later** — GNU Affero General Public License
- **SSPL-1.0** — Server Side Public License

See the `licenses/` directory in the repository for full license texts. The license texts govern; the summary below is a plain-language guide and does not replace them.

### What it costs

Nothing. There is no license key, no activation step, and no per-message, per-endpoint or per-seat
metering anywhere in the framework. Building, shipping and operating your own applications on
Excalibur is free of charge, including commercially and including when you run those applications
as a hosted service for your own customers.

The restrictions are on the framework itself, not on what you build with it — which is what the
table below sets out.

### What the Excalibur License permits, in plain terms

| Can I… | Under the Excalibur License 1.1 |
|---|---|
| Use the framework in my company's internal systems? | **Yes.** |
| Build a commercial application on it and sell it? | **Yes.** Your application is yours to sell, license and support. |
| Run my application as a SaaS product for my customers? | **Yes.** Hosting your own application is not hosting the framework. |
| Ship the framework inside my application to customers? | **Yes**, as a component of your application, keeping the license notices. |
| Modify the framework for my own use? | **Yes.** Mark modified files as modified. |
| Sell the framework itself, rebranded, repackaged or as a competing framework or SDK? | **No.** |
| Offer the framework's capabilities to others as a service — a hosted outbox, event store, dispatcher or operations dashboard, or a platform where customers run their own handlers on it? | **No.** |

If your use falls outside this table, read the license text and consult your own legal counsel.

### Sample code is Apache-2.0, not the framework licence

**The `samples/` directory is licensed under Apache-2.0**, which is a separate and more permissive
licence than the one above. Every source file there declares
`SPDX-License-Identifier: Apache-2.0`, and the full text is in
[`samples/LICENSE-APACHE-2.0.txt`](https://github.com/TrigintaFaces/Excalibur/blob/main/samples/LICENSE-APACHE-2.0.txt).

This is deliberate, and the reason is what samples are for: **reading one and pasting it into your own
application is the intended use.** Code you are meant to copy has to be licensed so that you can
actually copy it, including into a closed-source or commercial product, with no obligation to publish
your own source.

| Can I… | Answer |
|---|---|
| Copy a sample file into my application? | **Yes.** That file reaches you under Apache-2.0. |
| Keep my application closed-source after copying a sample? | **Yes.** Apache-2.0 asks for attribution, not disclosure. |
| Does copying a sample give me Apache-2.0 rights to the framework it calls? | **No.** The sample is Apache-2.0; the framework packages it references stay under the licence described above. |

The Apache-2.0 text governs the sample files; the summary in this table is a plain-language guide and
does not replace it.

---

*For legal questions, consult qualified legal counsel in your jurisdiction.*

## See Also

- [Compliance Overview](../compliance/index.md) - Compliance assistance features
- [Security](../security/index.md) - Security implementation guides
- [Support](../support.md) - Getting help and reporting issues
