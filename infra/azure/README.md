# Azure infrastructure examples

The Bicep templates describe an Azure-hosted installation with application hosting, PostgreSQL, Key Vault, artifact storage, and monitoring. They require your own subscription, identities, resource names, secrets, and authentication configuration.

Review every parameter before deployment. `main.dev.bicepparam` is an anonymized example, not a preconfigured environment. Deployment creates billable resources. The publishing task does not run these templates or deploy an application.

`scripts/deploy-azure.ps1` requires explicit resource-group and application names. It packages and deploys applications to those resources. Authentication, permissions, backup, network isolation, and monitoring remain the operator's responsibility.

Read [Known limitations](../../docs/KNOWN_LIMITATIONS.md). The templates do not make the project production-hardened, and the local DevAuth configuration must never be exposed publicly.
