namespace D365ConsultantAgent.Core.Abstractions;

/// <summary>Result of a FIX export (zip archived as artifact).</summary>
public sealed record SolutionExportResult(string SolutionUniqueName, string ArtifactRef);

/// <summary>
/// Capture d'une solution EXISTANTE de l'environnement (#78) : figer avant une intervention lourde.
/// </summary>
/// <param name="SizeBytes">
/// La taille de l'archive : c'est la seule preuve immediate qu'on a bien capture quelque chose.
/// Une solution vide s'exporte tres bien, et son zip fait quelques kilo-octets.
/// </param>
public sealed record SolutionCaptureResult(string SolutionUniqueName, string ArtifactRef, long SizeBytes);

/// <summary>Result of a Git snapshot (export + unpack + commit under tickets/&lt;WI&gt;/&lt;label&gt;).</summary>
public sealed record SolutionSnapshotResult(
    string SolutionUniqueName,
    string Label,
    string ArtifactRef,
    string RepoRelativePath,
    string? CommitId,
    bool Changed);

/// <summary>Result of a scoped publish of the FIX content.</summary>
public sealed record FixPublishResult(
    string SolutionUniqueName,
    IReadOnlyList<string> PublishedTables,
    int PublishedWebResources);

/// <summary>
/// FIX solution snapshots (cadrage §8.1): export to the artifact store, unpack (pac CLI) into
/// the customizations Git repo under tickets/&lt;WI&gt;/&lt;label&gt;, commit. The "before" snapshot is
/// triggered automatically by the first component-write tool of the run when a repo is configured.
/// </summary>
public interface ISolutionSnapshotService
{
    /// <summary>True when a customizations repo is configured (snapshots enabled).</summary>
    bool Enabled { get; }

    /// <summary>Exports the run's FIX to the artifact store (no Git involved).</summary>
    Task<SolutionExportResult> ExportAsync(Guid runId, CancellationToken cancellationToken = default);

    /// <summary>Export + unpack + commit under tickets/&lt;WI&gt;/&lt;label&gt; (label: before|after).</summary>
    Task<SolutionSnapshotResult> SnapshotAsync(
        Guid runId, string label, string? artifactRef = null, CancellationToken cancellationToken = default);

    /// <summary>Takes the "before" snapshot once per run (no-op when disabled, already taken, or no FIX yet).</summary>
    Task<SolutionSnapshotResult?> EnsureBeforeSnapshotAsync(Guid runId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Capture une solution <b>existante</b> de l'environnement, par son nom unique, et l'archive
    /// (#78).
    ///
    /// <para><b>Le manque, vecu le 05/08/2026</b> quand l'environnement jetable d'un client a du
    /// etre remplace en urgence : <c>ExportAsync</c> n'exporte que la FIX du run, et
    /// <c>add_component_segmented</c> refuse par construction d'ajouter une table entiere (I4). Il
    /// n'existait donc <b>aucun chemin</b> pour figer un environnement avant une intervention
    /// lourde.</para>
    ///
    /// <para><b>Pourquoi cela ne heurte pas I4.</b> L'invariant porte sur ce qu'on <b>construit</b>
    /// — une FIX segmentee, jamais une table entiere embarquee par commodite. Ici on ne construit
    /// rien : on LIT une solution que le client possede deja. Aucun composant n'est ajoute nulle
    /// part, aucune solution n'est creee, l'environnement n'est pas modifie.</para>
    /// </summary>
    Task<SolutionCaptureResult> CaptureAsync(
        Guid runId, string solutionUniqueName, CancellationToken cancellationToken = default);
}

/// <summary>Scoped publish of the run's FIX content (tables + web resources).</summary>
public interface IFixPublishService
{
    Task<FixPublishResult> PublishFixAsync(Guid runId, CancellationToken cancellationToken = default);
}
