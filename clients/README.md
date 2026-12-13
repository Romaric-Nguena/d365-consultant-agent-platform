# MCP client configuration

Configure the full local host or your own hosted instance. The supplied examples contain placeholders and do not provide access to a service.

For VS Code, `mcp.json` is a JSON-with-comments example for D365 Consultant Agent and companion services. Configure only the services you intend to use. For Visual Studio, `vs/.mcp.json` uses strict JSON and requires literal values rather than VS Code input substitutions.

For a local full-host stdio connection, configure your MCP client to launch `dotnet run --project <absolute-path>/src/D365ConsultantAgent.Mcp -- --stdio`, with the repository as its working directory and configuration supplied securely to that process. Use your client's native MCP configuration schema. The control database and client schema/profile must already be configured.

HTTP development connections use `http://localhost:5254/mcp` and `X-D365ConsultantAgent-Tenant` for the provisioned local schema. Hosted connections use your own environment connector URL and Entra/access configuration. Never expose DevAuth publicly.

The `roles` directory and `.github/agents`/`.github/prompts` contain existing role templates; some are in French. Review and adapt them to your process. Prompt instructions are not a security boundary.

See [Getting started](../docs/GETTING_STARTED.md) for the application setup and [Known limitations](../docs/KNOWN_LIMITATIONS.md) for operating constraints.
