# Commercial Use Notice

**English** | [简体中文](COMMERCIAL.md)

This document explains the licensing boundaries and practical guidance for commercial use of this project.

**It does not modify or replace the [MIT License](../LICENSE).** Licensing of the code is governed by MIT. This notice only clarifies what MIT does not cover (name, trademark, compliance boundaries) and offers practical advice for commercial deployment.

---

## 1. What the license permits

This project is released under the **MIT License**.

| You may | Condition |
|---------|-----------|
| Use commercially (internal deployment, paid services, embedding in commercial products) | Retain the copyright and permission notices |
| Modify the source, build derivative works | Same as above |
| Redistribute, including paid redistribution | Same as above |
| Deploy privately without publishing your changes | Same as above |

| You may not | Reason |
|-------------|--------|
| Remove or hide the copyright notice or LICENSE file | Violates MIT |
| Claim the copyright in this project as your own | Violates MIT |
| Use the project name or logo to imply official endorsement | See section 3 |

MIT does not require you to open-source your modifications, pay a fee, or promote the project.

### Copyright notice (mandatory, must not be removed)

**Under no circumstances may the following copyright notice be removed, hidden, or altered:**

```
Copyright © 2026 Matrix Studio
```

This applies to all of the following:

| Scenario | Requirement |
|----------|-------------|
| Distributing source copies | Keep the LICENSE file and the copyright notice |
| Distributing binaries or build artifacts | Keep the LICENSE and notice (in an accompanying NOTICE file or docs) |
| Embedding in a commercial product | Keep the original attribution in your third-party notices |
| Publishing modified versions | You may add your own attribution, but must not remove or replace the original |
| Building Docker images or deb/rpm packages | Keep the original notice inside the image or package metadata |
| Offering a paid service | State the original author in the service description or About page |

This is a mandatory condition of the MIT License, not an optional recommendation. Removing it constitutes copyright infringement; the rights holder may demand cessation of use, public correction, and damages.

## 2. Recommendations for commercial use (not required)

The following are suggestions, not license conditions:

- Mention "based on SteamPP CLI" in your product's About page or third-party notices so users can trace issues upstream
- When offering a paid service, take on your own SLA, support, and security response obligations
- Run your own security review before large-scale commercial deployment (the self-signed CA and local proxy model involve endpoint trust chains)
- If you change default settings (especially `listen_ip`), document it clearly for your users

## 3. Name and trademark

MIT licenses the **code**. It does not grant any trademark rights to the project name or logo.

- You may ship a product based on this code, but please **rename it and replace the logo**
- Do not market it as "SteamPP official", "SteamPP Enterprise Edition", or similar without permission
- This project has no affiliation with Watt Toolkit (formerly Steam++) or its developers

To use the project name in commercial promotion, contact us for written permission first.

## 4. Compliance boundaries

This tool only accelerates connectivity to legitimate websites. It provides **no capability to circumvent network censorship**.

When deploying commercially, you are responsible for ensuring:

| Prohibited | Reason |
|------------|--------|
| Binding `listen_ip` to `0.0.0.0` and exposing it | Turns it into a public proxy, easily abused and likely to trigger cloud provider risk controls |
| Accessing content prohibited by law | Violates applicable regulations |
| Operating a paid proxy service without the required business license | May constitute unlicensed operation |
| Large-scale scraping, attacks, or bypassing access controls | Violates target site terms and may be unlawful |

The project listens on `127.0.0.1` by default and is local-only. Any consequences of exposing it to the network rest with the deployer.

## 5. Disclaimer

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT.

TO THE MAXIMUM EXTENT PERMITTED BY APPLICABLE LAW, THE AUTHORS AND CONTRIBUTORS SHALL NOT BE LIABLE FOR ANY DIRECT, INDIRECT, INCIDENTAL, SPECIAL, OR CONSEQUENTIAL DAMAGES ARISING FROM THE USE OF THIS SOFTWARE, INCLUDING BUT NOT LIMITED TO SERVICE INTERRUPTION, DATA LOSS, BUSINESS LOSS, OR THIRD-PARTY CLAIMS.

## 6. Commercial licensing and support

Contact us via repository issues or email for:

- Commercial permission to use the project name or logo
- Technical support and custom development for private deployments
- Security assessment and compliance consulting
- Commercial licensing agreements (if you need closed-source distribution beyond MIT's attribution requirement)

## 7. License changes

Future versions may change the license. **A released version keeps the license it was published under, permanently.** Changes apply only to new versions.

---

This document is not legal advice. Consult a qualified lawyer before large-scale commercial deployment.
