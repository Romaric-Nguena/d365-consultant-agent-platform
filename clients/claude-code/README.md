# Claude Code configuration

The header-helper scripts support hosted Entra-protected D365 Consultant Agent connections when the client's OAuth registration flow is not compatible with that identity setup. They request an access token from an existing Azure CLI session and return an Authorization-header JSON object to the client.

Replace the resource application placeholder in the helper with your own D365 Consultant Agent API application identifier. Configure the helper through the MCP client's supported authenticated-header mechanism. Do not paste the token into configuration or source control. The helper's stdout contains credentials; keep it private and do not run it in public logs.

`CLAUDE.example.md` is an existing French instruction template for a consultant workspace. Review it and the role templates before use. Local stdio is also supported by the full host with separately configured database/profile/platform access; see [Getting started](../../docs/GETTING_STARTED.md).
