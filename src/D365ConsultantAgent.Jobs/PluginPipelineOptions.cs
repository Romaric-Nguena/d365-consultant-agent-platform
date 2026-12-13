namespace D365ConsultantAgent.Jobs;

/// <summary>
/// Plugin pipeline settings (section <c>D365ConsultantAgent:Plugins</c>, F-502): the local working copy
/// of the client's plugins repository and the template folder. No secret here (I9).
/// </summary>
public sealed class PluginPipelineOptions
{
    public const string SectionName = "D365ConsultantAgent:Plugins";

    /// <summary>Working copy of the plugins repository (git). Required by the pipeline tools.</summary>
    public string? RepoPath { get; set; }

    /// <summary>Conforming project templates. Defaults to the repo's templates/plugin folder.</summary>
    public string? TemplatesPath { get; set; }

    /// <summary>Build/test timeout.</summary>
    public int TimeoutMinutes { get; set; } = 15;

    /// <summary>
    /// La copie de travail **du consultant** : le dossier qu'il a ouvert dans son IDE
    /// (<c>D365ConsultantAgent:Runner:WorkspacePath</c>).
    ///
    /// <para><b>Le défaut que ça corrige, mesuré le 12/08/2026.</b> Le runner clonait le dépôt du
    /// client dans <c>%TEMP%</c>, dérivé de l'URL. Sur un serveur partagé, cette dérivation isole
    /// les clients — c'était sa raison d'être (F-707). Sur le **poste d'un consultant**, elle
    /// n'isole rien : il n'y a qu'un dépôt, celui qu'il a ouvert. Elle produisait donc **deux copies**,
    /// et l'agent écrivait dans celle que l'humain ne voit pas : code invisible dans l'éditeur,
    /// inéditable à la main, et l'obligation de « pousser avant de compiler » pour que les deux se
    /// rejoignent.</para>
    ///
    /// <para>Renseigné, ce chemin devient la copie de travail — après vérification que son
    /// <c>origin</c> est bien le dépôt déclaré pour ce client. Vide, le comportement d'avant est
    /// conservé (clone temporaire), ce qui reste juste pour une CI ou un poste sans clone.</para>
    /// </summary>
    public string? WorkspacePath { get; set; }
}
