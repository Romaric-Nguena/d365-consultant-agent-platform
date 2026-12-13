# D365 Consultant Agent

**AI-assisted maintenance and delivery for Dynamics 365 and Microsoft Power Platform consultants.**

D365 Consultant Agent connects an MCP-compatible AI assistant to a structured engineering toolset for Microsoft Dataverse. It helps functional and technical consultants investigate change requests, prepare implementation plans, make targeted customizations, and assemble reviewable delivery evidence.

The goal is to spend less time switching between tickets, metadata, source code, deployment tools, and delivery notes and more time understanding the business requirement and reviewing the result.

> **Project status: experimental, consultant-supervised software.** Use a disposable development environment. The current approval mechanism, environment restrictions, and delivery lifecycle have known limitations. Read [Known limitations](docs/KNOWN_LIMITATIONS.md) before connecting any environment. D365 Consultant Agent is not an autonomous production deployment system.

## Why it exists

A small Dynamics 365 change often spans several tools: a work item, solution components, form scripts, a plugin project, source control, testing, and a release handover. The implementation may be short; reconstructing the context and keeping the evidence consistent often takes longer.

D365 Consultant Agent brings these steps into one ticket-linked workflow. The consultant remains responsible for decisions, approvals, validation, and release promotion. The assistant works through explicit tools with structured inputs, rather than relying on a chat transcript as the only record of what happened.

## For functional consultants

| Daily activity | How D365 Consultant Agent helps |
| --- | --- |
| Understand a reported issue | Search metadata, inspect components, and connect the ticket to the affected tables, forms, views, and business behavior. |
| Turn a business request into an actionable change | Build a proposed intervention plan that technical reviewers can inspect before implementation. |
| Make routine configuration changes | Use semantic operations for columns, relationships, choices, views, and targeted form changes. |
| Prepare acceptance testing | Use the analysis, proposed changes, and delivery evidence as a starting point for business validation. |
| Explain what changed | Generate a delivery report linked to the work item, run history, quality results, and available source changes. |

For example, a request to add a field to an expense form can become a sequence of metadata inspection, a proposed column/form change, consultant review, implementation in Dev, and a delivery report. The assistant does not need to invent a complete FormXML document.

## For technical consultants

| Daily activity | How D365 Consultant Agent helps |
| --- | --- |
| Investigate an unfamiliar implementation | Search metadata and indexed C#/JavaScript repositories, inspect plugin registrations, and read execution traces. |
| Develop plugins and form scripts | Scaffold code, work in Git branches, compile plugins, run tests, and register supported plugin components. |
| Keep changes aligned with project conventions | Apply publisher allowlists, configurable naming rules, and checks for unsupported JavaScript patterns. |
| Prepare a reviewable delivery | Export and unpack supported solution changes, generate reports, and create Azure DevOps pull requests and work-item updates. |
| Resume maintenance work | Inspect persisted runs, plans, logs, artifacts, and component locks instead of reconstructing everything from a conversation. |

These are workflow capabilities, not a measured productivity guarantee. Review the generated code and changes as you would any other contribution.

## What is implemented

- **MCP server:** Streamable HTTP and local stdio transports using the official C# MCP SDK.
- **Investigation:** metadata snapshots and search, component inspection, C#/JavaScript code indexing, plugin registration inspection, and plugin trace diagnostics.
- **Dataverse customization:** tables, columns, relationships, choices, views, semantic form patches, JavaScript web resources, modern command buttons, and model-driven app configuration.
- **Engineering tools:** plugin/script scaffolding, Git operations, local builds and unit tests, supported plugin assembly/package registration, and step configuration.
- **Delivery evidence:** ticket-linked runs, action logs, persisted plan hashes, component locks, segmented FIX solutions, solution exports, snapshots, quality checks, and delivery reports.
- **Azure DevOps integration:** work items, source/delivery repositories, pull requests, and delivery updates.
- **Administration:** a React/TypeScript console and .NET API for organizations, client profiles, environment connections, publisher settings, access, suspension, and usage visibility.
- **Limited additional Power Platform support:** inspection and scalar-parameter patches for existing solution cloud flows; discovery and narrowly scoped property patches for existing Git-integrated canvas-app source.

Coverage varies by component type. Full cloud-flow composition, full canvas-app authoring/deployment, automated release promotion, and autonomous orchestration are not complete workflows.

## A typical workflow

```mermaid
flowchart LR
    A[Work item] --> B[Investigate metadata and code]
    B --> C[Propose a plan]
    C --> D[Consultant review]
    D --> E[Targeted Dev changes]
    E --> F[Build and quality checks]
    F --> G[Report and source review]
    G --> H[Human-managed release]
```

The repository includes Analyst, Architect, Developer, and Tester instruction templates. These support the workflow; they do not establish an independent security boundary. In particular, recording a plan hash does not prove that a human approved it or that every requested operation matches that plan.

## Architecture and execution options

D365 Consultant Agent is a .NET 8 application with a PostgreSQL control database, a Dataverse integration layer, job tooling, and an administration console. An MCP client supplies the AI model and the conversation; no particular LLM provider is required by the tool implementation.

| Option | Execution and dependencies |
| --- | --- |
| Local development | Run the full MCP host over stdio or localhost HTTP, with PostgreSQL and filesystem artifacts. Client schema/profile provisioning and environment configuration are still required. |
| Hosted MCP | Run the HTTP host with configured authentication and environment access. The included deployment templates target Azure. |
| Consultant runner | Run local stdio tools for source control/build work while calling a hosted governance service. This mode still depends on that service. |

**Authentication today:** hosted consultant access uses Microsoft Entra; Dataverse access has its own credentials. General-purpose identity-provider support and a lightweight local profile-based onboarding experience remain future work. Local stdio support already exists, but it does not remove PostgreSQL, configuration, or provisioning requirements.

See [Architecture](docs/ARCHITECTURE.md) and [Getting started](docs/GETTING_STARTED.md).

## Build and test

Prerequisites: the **.NET 8 SDK** and Docker running Linux containers. Build the console with Node.js 20 and npm. Git and the Power Platform CLI are needed for the workflows that invoke them; plugin builds also need the appropriate .NET Framework reference assemblies.

```powershell
git clone https://github.com/Romaric-Nguena/d365-consultant-agent-platform.git
cd d365-consultant-agent-platform
dotnet build
dotnet test

npm ci --prefix console
npm run build --prefix console
```

Integration tests start disposable PostgreSQL/Azurite containers. `tests/default.runsettings` excludes tests that require real Dataverse or Azure DevOps access. A command-line `--filter` replaces that filter; do not remove the exclusions accidentally.

To configure and run the applications, follow [Getting started](docs/GETTING_STARTED.md). Do not expose `DevAuth` or an unprotected development console on a public interface.

## Repository layout

```text
src/D365ConsultantAgent.Mcp/           MCP hosts, tools, authentication, and runner
src/D365ConsultantAgent.Core/          Domain models, interfaces, and validation rules
src/D365ConsultantAgent.ControlPlane/  PostgreSQL persistence, migrations, and services
src/D365ConsultantAgent.Dataverse/     Dataverse access and component operations
src/D365ConsultantAgent.Knowledge/     Metadata and code knowledge services
src/D365ConsultantAgent.Jobs/          Git, builds, exports, checks, and delivery tooling
src/D365ConsultantAgent.AdminApi/      Administration API
console/                   React and TypeScript administration UI
clients/                   MCP configuration and agent instruction templates
templates/                 Plugin and JavaScript scaffolding templates
tests/                     Unit and integration suites
infra/                     Local containers and Azure infrastructure templates
```

## Public source snapshot

This publication starts with a reviewed source snapshot. It excludes private development history, operational journals, organization-specific configuration, reference corpora, environment exports, and local build artifacts. Example identities and infrastructure settings are anonymized. Older source comments and some agent templates remain in French; the public overview and setup documentation are in English.

No customer baseline, customer dataset, deployment credential, or running hosted service is supplied. Synthetic fixtures and local container credentials are for development only.

## Contributing and security

Bug reports and focused improvements are welcome. Read [Contributing](CONTRIBUTING.md), [Security](SECURITY.md), and [Known limitations](docs/KNOWN_LIMITATIONS.md). Never attach customer data, environment exports, credentials, or unredacted logs to public issues.

**License:** no open-source license has been granted in this repository yet. Public visibility does not grant permission to reuse or redistribute the code. Third-party dependencies retain their respective licenses.

D365 Consultant Agent is an independent project. Microsoft, Dynamics 365, and Power Platform are trademarks of their respective owner; this project is not an official Microsoft product.
