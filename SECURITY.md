# Security

D365 Consultant Agent is experimental software intended for isolated development environments. Read [Known limitations](docs/KNOWN_LIMITATIONS.md), especially the approval and environment-enforcement limits.

The public snapshot updates `Microsoft.Identity.Web` to 4.16.1, the patched 4.x version listed in [GHSA-699m-v2jh-245p](https://github.com/advisories/GHSA-699m-v2jh-245p). This dependency update does not establish that the wider application is production-hardened.

Never commit credentials or submit them through public issues. Store real secrets outside the repository. Example database/container credentials and synthetic test identities are not production credentials. Generated plugin signing keys and environment exports must also stay out of public commits.

To report a vulnerability, use this repository's private vulnerability reporting feature if available. If it is unavailable, contact the maintainer through an existing private channel and ask for a secure reporting route. Do not post exploit details, customer identifiers, or secrets publicly. No response-time or security-support guarantee is currently offered.

If a real credential is exposed, revoke or rotate it at its provider; deleting it from the latest Git revision does not remove exposure from history or existing clones.
