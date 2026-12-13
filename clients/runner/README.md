# Consultant runner

The runner exposes local engineering tools over stdio. It uses Git and build tooling on the consultant workstation. In thin-runner mode, set `D365ConsultantAgent__Runner__GovernanceUrl` to your own hosted governance endpoint and configure its authenticated token provider. This mode does not eliminate the hosted service dependency.

For direct local development, the full host instead requires `ConnectionStrings__ControlPlane`, a provisioned tenant/profile, and the relevant platform configuration. Launch with `dotnet run --project src/D365ConsultantAgent.Mcp -- --stdio` from the repository root.

`scripts/publish-runner.ps1` packages a self-contained executable and includes templates/instructions. The SDK and framework reference assemblies are still needed when the runner builds plugins. Credentials must come from protected configuration, not from distributed appsettings files.

See [Architecture](../../docs/ARCHITECTURE.md), [Getting started](../../docs/GETTING_STARTED.md), and [Known limitations](../../docs/KNOWN_LIMITATIONS.md).
