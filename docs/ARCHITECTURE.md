# Architecture

D365 Consultant Agent separates the consultant's MCP client, engineering tools, persistent workflow state, and external platforms.

```mermaid
flowchart TB
    Client[Consultant and MCP client] --> Host[MCP HTTP or stdio host]
    Host --> Tools[Investigation and semantic engineering tools]
    Tools --> DB[(PostgreSQL control database)]
    Tools --> DV[Dataverse Dev environment]
    Tools --> Git[Git and Azure DevOps]
    Tools --> Jobs[Build and quality tooling]
    Tools --> Artifacts[Filesystem or Blob artifacts]
    Console[Administration console] --> API[Admin API]
    API --> DB
    Runner[Local consultant runner] --> Hosted[Hosted governance endpoints]
    Runner --> Jobs
```

The MCP client supplies the LLM and orchestration. The .NET host exposes structured tools and persists runs, plans, logs, and component locks. Semantic tools construct or patch supported component definitions server-side, instead of asking the model for whole-component XML/JSON.

PostgreSQL uses schema-per-client persistence with versioned EF Core migrations. The administration API provisions schemas/profiles and manages routing/access records. Per-organization infrastructure templates also exist; do not infer automatic database/container isolation from those templates alone.

External integrations have testable interfaces, including `IDataverseGateway`, `IWorkTracker`, `IArtifactStore`, and `IKnowledgeStore`. Local filesystem storage and Azure Blob storage are available for artifacts. The included hosted infrastructure uses Azure, Entra, Key Vault, and Application Insights. Moving a hosted installation to a different provider requires work on authentication, secret storage, and operations.

The local full stdio host connects directly to configured control/database/platform services. The thin runner instead calls a hosted governance service for selected local engineering operations. These two modes have different prerequisites.

Publisher allowlists, naming rules, structured component operations, logging, and plan-hash checks improve consistency. Their precise limits matter: see [Known limitations](KNOWN_LIMITATIONS.md) before designing a security boundary or release process around them.

Default naming checks use the publisher prefix plus a lowercase stem. Table stems use letters/digits; column conventions include `id` for lookups, `date` for dates, `code` for choices, `int` for integers, `dec` for decimals, `currency` for money, and an `is` prefix for Boolean stems. Client profile configuration can override supported patterns. JavaScript web-resource names use a lowercase publisher prefix and a `.js` extension. These are configurable product defaults, not universal Microsoft naming requirements.

The public snapshot omits private governance records and reference material. References to historical feature IDs in source comments explain implementation history; they are not public issue numbers or a complete release roadmap.
