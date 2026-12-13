# Getting started

Use a disposable Dataverse development environment and local development infrastructure. The source does not contain a ready-to-use client profile or hosted instance.

## 1. Check prerequisites

Install the .NET **8 SDK**, Git, Docker with Linux containers, and Node.js 20/npm for the console. `global.json` selects .NET 8; a newer major SDK alone does not satisfy it. Install the Power Platform CLI for export/unpack workflows. Building generated plugins requires their target framework's reference assemblies.

Configure your Git author name and email before running Git-backed tools or tests. They create real commits in disposable repositories and need the same identity configuration as any other Git workflow. The CI supplies a synthetic author/committer identity through environment variables scoped to its test step.

```powershell
dotnet --version
docker info
git --version
```

## 2. Run the tests without client connections

```powershell
dotnet build
dotnet test
```

The integration suite creates its own disposable containers. It does not need the Compose stack below. Real-environment tests carry `RequiresDataverse` or `RequiresAdo` and are excluded by default. Keep those exclusions when using a custom test filter.

## 3. Start local application infrastructure

```powershell
docker compose -f infra/docker-compose.dev.yml up -d
```

This starts PostgreSQL and Azurite. Its fixed database credentials are local development examples. Keep these ports on your development machine, restrict access with your local network configuration, and never reuse these credentials for a hosted deployment.

In each terminal used to start a .NET host:

```powershell
$env:ConnectionStrings__ControlPlane = 'Host=localhost;Port=5432;Database=d365agent;Username=d365agent;Password=d365agent_local_dev'
$env:D365ConsultantAgent__DefaultTenant = 'local'
$env:D365ConsultantAgent__Auth__Mode = 'DevAuth'
```

These values configure local services. Do not copy real Dataverse secrets into files, commands committed to Git, chat messages, or MCP configuration examples. Use a protected secret source, project user-secrets, or process environment variables.

The public copy uses different `UserSecretsId` lookup keys from the private development project. It does not automatically load the original project's workstation secrets.

## 4. Start the administration API and console

Run the API from a terminal with the local configuration above:

```powershell
dotnet run --project src/D365ConsultantAgent.AdminApi --urls http://localhost:5210
```

In another terminal:

```powershell
npm ci --prefix console
npm run dev --prefix console
```

Open the local address reported by Vite. Its `/api` proxy targets port 5210. Provision an organization/client environment through the console, using a schema such as `local`. Set the intended development Dataverse connection, allowed publishers, naming conventions, and any source/delivery repository connections required by your workflow.

Starting the MCP process alone does not provision this client schema and profile. Empty connection configuration is expected to return an actionable error when a tool needs that connection.

## 5. Start the MCP host

For localhost HTTP:

```powershell
dotnet run --project src/D365ConsultantAgent.Mcp --urls http://localhost:5254
```

The development endpoint is `http://localhost:5254/mcp`; development clients can select the provisioned tenant using `X-D365ConsultantAgent-Tenant`. Hosted connectors use environment-specific paths and a different authentication/access setup.

For stdio, let the MCP client launch:

```powershell
dotnet run --project src/D365ConsultantAgent.Mcp -- --stdio
```

Set its working directory to the repository root and supply configuration to that process. Logs go to stderr; stdout is reserved for MCP. See [client configuration](../clients/README.md).

## 6. Connect only a Dev environment

The Dataverse configuration supports `Dataverse:Url`, `TenantId`, `AuthMode`, `ClientId`, and `ClientSecret`, or corresponding double-underscore environment-variable names. Prefer an application identity with appropriately restricted permissions. Do not put secret values in client profile JSON: connection records use secret references.

Azure DevOps delivery requires an organization, project, repository configuration, and appropriately scoped authentication supplied securely. Those integrations remain Azure DevOps integrations even though this source repository is hosted on GitHub.

Inspect the environment identity, publisher selection, and target components before any write. Read [Known limitations](KNOWN_LIMITATIONS.md); the operating rule to use Dev is not comprehensive environment-type enforcement.

## Troubleshooting

- **No compatible SDK:** install a .NET 8 SDK, then check `dotnet --version` from the repository root.
- **Container startup failures:** check Docker, connectivity to image registries, and the complete error. A cold Docker cache has previously caused `No such image: testcontainers/ryuk:...`; after the image is available, rerun the suite. A successful rerun does not fix unrelated intermittent tests.
- **Missing schema/profile:** complete local onboarding through AdminApi before using tenant-scoped tools.
- **MCP stdio protocol errors:** ensure the launched process does not write banners, tokens, or logs to stdout.
- **Authentication/client compatibility:** Entra integration varies between MCP clients. Configure your own application, authority, resource, and environment access; sample URLs do not point to a service.

