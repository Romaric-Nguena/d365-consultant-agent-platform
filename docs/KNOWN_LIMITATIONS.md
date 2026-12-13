# Known limitations

This is an experimental, consultant-supervised engineering project. The following limits affect how it can be used safely and what its output establishes.

- **Plan approval is not independent human attestation.** The tools can record approvals with a supplied approver name. Plan-hash verification does not establish that a human independently approved the plan, and it does not comprehensively constrain tool arguments to that plan's contents.
- **Dev-only use remains an operating constraint.** Do not assume that every target environment's type and every configured write-scope property are enforced centrally. Use isolated Dev credentials and verify the actual target before writes.
- **Development authentication provides no identity protection.** Keep `DevAuth`, the development administration API, and local container ports isolated from untrusted networks. Hosted access currently uses Entra and environment access configuration.
- **Segmented solution exports are not full customer backups.** A FIX export contains the scoped change and references, not a recoverable baseline of the whole customer environment. Snapshot availability depends on configured infrastructure and capabilities.
- **Release promotion is human-managed.** The lifecycle can inspect closure prerequisites, but it does not provide a complete built-in promotion workflow. Run state may lag behind delivery actions; validate actual platform and source-control state.
- **Some read/refresh workflows have gaps.** Missing option-set reads, metadata-refresh timeouts, branch reuse/reporting, and source pull-request detection need further work.
- **Runner and server compatibility requires attention.** Both sides must agree on tool contracts and supported capabilities; version drift can cause confusing outcomes.
- **Modern command editability needs platform verification.** The implementation's name-shape checks are not proof that the Microsoft designer will expose every command. Existing legacy names may require a deliberate migration.
- **Power Automate and canvas support is narrow.** Existing-flow parameter patches and constrained existing canvas-source property patches do not constitute full authoring, composition, or deployment support.
- **Some process-launching integration tests are intermittent.** Isolated success after a failed full run is evidence of instability, not proof that the test suite is always reliable.

Human review, independent testing, least-privilege environment access, baseline backups, and your normal release controls remain necessary. Do not connect this project to production to evaluate it.
