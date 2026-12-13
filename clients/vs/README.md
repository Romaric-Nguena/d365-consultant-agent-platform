# Visual Studio example

Copy `.mcp.json` into the location supported by your Visual Studio MCP setup and replace every environment, organization, runner path, and application identifier placeholder. Keep the file as strict JSON. VS Code `${input:...}` substitutions are not interchangeable with Visual Studio configuration.

The example declares both hosted D365 Consultant Agent and a local runner. The runner performs local source/build work and depends on configured hosted governance endpoints. Authentication and environment access must be configured for your own instance. Never add Dataverse secrets or access tokens to the committed configuration.

See the [client overview](../README.md) and [Getting started](../../docs/GETTING_STARTED.md).
