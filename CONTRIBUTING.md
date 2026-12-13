# Contributing

Start with a focused issue or pull request describing the problem, expected behavior, and a synthetic reproduction. Never include customer data, real environment exports, access tokens, or internal project records.

Use .NET 8 and the official C# MCP SDK. Keep external access behind interfaces and preserve additive database migrations. Semantic tools should construct and validate supported component definitions on the server. Keep logs off stdout in stdio mode.

For changes, run `dotnet build` and the relevant tests. Integration tests need Docker. Default test settings exclude real Dataverse/Azure DevOps tests; maintain that exclusion when adding filters. For console changes, run `npm ci --prefix console` and `npm run build --prefix console`.

Prefer targeted, readable changes with regression coverage for meaningful behavior. Describe limitations honestly and update setup instructions when configuration changes.

No open-source license has been selected for this publication. Discuss reuse, redistribution, or contributions that require a specific license with the repository owner before proceeding.
