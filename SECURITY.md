# Security policy

BlockFlow is a security library, so we take reports seriously and are grateful for them.

## Supported versions

| Version | Supported |
|---|---|
| `Semavex.BlockFlow` 2.x (preview) | Yes. Fixes ship in the next release. |
| `BlockFlow.Core` 1.x | No. Discontinued; please move to 2.x. |

## Reporting a vulnerability

**Please don't report security problems in public issues, discussions or pull requests.**

Report them privately through GitHub: open this repository's **Security** tab and choose
**Report a vulnerability**.

Please include:

- the package and version affected,
- what the problem is and what an attacker could do with it,
- steps to reproduce it, or a proof of concept,
- any ideas you have for a fix.

We'll confirm we've received your report, keep you updated while we investigate, and credit you
in the release notes when the fix ships, unless you'd rather stay anonymous.

## What counts as a vulnerability

Anything that breaks BlockFlow's security guarantees, for example:

- reading `[Encrypted]` data without the encryption key,
- changing, inserting, deleting or reordering history without verification detecting it,
- recovering data after it was erased by destroying its key,
- SQL injection or other ways to run unintended database commands through BlockFlow.

Problems that require an attacker to already control your application process or its keys are
generally outside what BlockFlow can protect against; the [threat model](docs/threat-model.md)
spells this out.
