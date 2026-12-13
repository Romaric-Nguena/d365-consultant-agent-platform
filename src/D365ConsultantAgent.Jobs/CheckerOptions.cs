namespace D365ConsultantAgent.Jobs;

/// <summary>
/// Configuration du Solution Checker via l'API Power Apps Checker (section <c>D365ConsultantAgent:Checker</c>).
/// Cette voie n'utilise **aucun binaire externe** — elle remplace `pac solution check`, qui exige
/// le CLI absent du conteneur hébergé (constat du 20/07/2026). Elle tourne donc en ligne comme en
/// local.
/// </summary>
public sealed class CheckerOptions
{
    public const string SectionName = "D365ConsultantAgent:Checker";

    /// <summary>
    /// Géographie du service Checker (préfixe de <c>…api.advisor.powerapps.com</c>) : là où les
    /// fichiers et rapports transitent temporairement. Le service route de toute façon vers la
    /// région la plus proche ; on garde `unitedstates` par défaut car joignable partout.
    /// Pour la résidence des données, aligner sur la géographie de l'environnement Dataverse.
    /// </summary>
    public string Geography { get; set; } = "unitedstates";

    /// <summary>
    /// Id du ruleset à utiliser. Vide = résolu dynamiquement en cherchant le ruleset nommé
    /// « Solution Checker » (aucun GUID codé en dur, robuste aux changements de service).
    /// </summary>
    public string? RulesetId { get; set; }
}
