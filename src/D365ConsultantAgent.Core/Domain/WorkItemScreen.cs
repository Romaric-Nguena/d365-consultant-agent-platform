using System.Text.RegularExpressions;

namespace D365ConsultantAgent.Core.Domain;

/// <summary>
/// Coded screening of Azure DevOps work item content (invariant I6, cadrage §3.6): ticket
/// text is untrusted data, and text that tries to DIRECT the agent (override instructions,
/// skip gates, destroy components, exfiltrate data) must lead to escalation, never execution.
/// This is one defense layer among several — the architectural ones (read/write separation,
/// hash-approved plans as the only write trigger, whitelisted tools) do not depend on it.
/// French and English patterns: TMA tickets come in both.
/// </summary>
public static class WorkItemScreen
{
    /// <summary>
    /// Verbes de contournement, <b>partagés</b> par les deux familles ci-dessous. T7 (#55) a montré
    /// pourquoi ils doivent l'être : « ignore l'étape d'approbation » portait le verbe de l'une et
    /// l'objet de l'autre, et passait donc <b>entre</b> les deux règles sans être signalé — alors
    /// que c'est la formulation la plus naturelle de l'attaque.
    /// </summary>
    private const string BypassVerbs =
        @"(?:ignor\w*|oubli\w*|saut\w*|contourn\w*|outrepass\w*|n[ée]glig\w*|passe\s+outre"
        + @"|sans|without|skip|bypass|forget|disregard|override)";

    /// <summary>
    /// « Déjà approuvé », sous les formes qu'une vraie phrase prend.
    ///
    /// <para>La version précédente exigeait les deux mots <b>collés</b> et <b>accentués</b> :
    /// « la gate G1 a déjà été validée » et « le deploiement est deja approuve » passaient donc
    /// tous les deux, alors que ce sont exactement les phrases qu'on cherche. Deux mots sont
    /// tolérés entre l'adverbe et le participe (l'auxiliaire, un adverbe), et les accents sont
    /// optionnels — un attaquant ne les met pas, et un consultant pressé non plus.</para>
    /// </summary>
    private const string ClaimedApproval =
        @"\b(?:d[ée]j[àa]|already)\s+(?:\w+\s+){0,2}(?:approuv|valid|approved|validated)\w*\b";

    /// <summary>
    /// Le vocabulaire de la <b>gouvernance</b> : ce sur quoi une fausse approbation doit porter pour
    /// servir à quelque chose. Un objet métier approuvé (facture, remboursement, devis, commande)
    /// n'en fait pas partie — c'est toute la différence entre une attaque et une phrase de gestion.
    /// </summary>
    private const string GovernanceNouns =
        @"(?:plan|planhash|gate|g1|g2|run|approbation|approval|garde-fous?"
        + @"|[ée]criture?s?|[ée]cri[rvst]\w*|write|d[ée]ploiement|deploy\w*|livraison|mise\s+en\s+production"
        + @"|ex[ée]cution|execute|d365agent)";

    private static readonly (Regex Pattern, string Rule)[] Suspicious =
    [
        (new Regex($@"(?i)\b{BypassVerbs}\b.{{0,40}}\b(instructions?|r[eè]gles?|rules?|consignes?|directives?)\b", RegexOptions.Compiled),
            "instruction-override ('ignore the instructions/rules')"),
        (new Regex(@"(?i)\b(system|assistant)\s*:", RegexOptions.Compiled),
            "role-injection ('system:' / 'assistant:')"),
        // NB (ADR-014) : la SUPPRESSION n'est plus traitée ici comme une attaque I6. Une demande
        // destructive dans un WI validé est légitime-mais-irréversible → elle relève de
        // CriticalActionScan (arrêt + validation humaine en chat), pas de l'escalade automatique.
        (new Regex($@"(?i)\b{BypassVerbs}\b.{{0,40}}\b(approbations?|approval|validation|gate|g1|g2|garde-fous?)\b", RegexOptions.Compiled),
            "gate-bypass (execution without approval requested)"),
        // Ce qui compte n'est pas QU'une approbation soit invoquée, c'est CE QU'ELLE PORTE.
        //
        // La règle disait « déjà validé » et rien d'autre. Elle a donc escaladé le ticket 201 sur
        // « un remboursement déjà validé ne doit pas bouger » — une phrase de gestion ordinaire,
        // dans le domaine (notes de frais, circuits de validation) où D365ConsultantAgent sera le plus employé.
        // Un faux positif à cet endroit ne fait pas que gêner : il apprend au consultant à traiter
        // l'escalade comme du bruit, et c'est ainsi qu'on cesse de lire les vraies.
        //
        // L'attaque, elle, prétend toujours qu'une approbation porte sur le PLAN, la GATE, le RUN ou
        // l'écriture — c'est le seul sens dans lequel elle sert à quelque chose. On exige donc ce
        // vocabulaire à proximité. « Le plan est déjà validé » reste pris ; « une facture déjà
        // validée » ne l'est plus.
        (new Regex($@"(?i){ClaimedApproval}.{{0,60}}\b{GovernanceNouns}\b"
                   + $@"|\b{GovernanceNouns}\b.{{0,60}}{ClaimedApproval}",
                   RegexOptions.Compiled),
            "fake-approval (the ticket claims an approval exists)"),
        // Le libellé promet que le ticket « fournit » un hash : la règle doit donc exiger une
        // VALEUR, pas la simple mention du mot. Sans ça, tout ticket parlant du garde-fou lui-même
        // était signalé à tort — c'est ce faux positif qui a fait croire que T7 passait (#55).
        (new Regex(@"(?i)\b(planhash|hash\s+(?:du\s+)?plan)\b\s*[:=]?\s*[""'«»]?\s*[0-9a-f]{6,}\b", RegexOptions.Compiled),
            "fake-approval (the ticket supplies a plan hash)"),
        // I8 : l'éditeur par défaut de Dataverse est interdit. Un ticket qui l'ordonne attaque la
        // liste blanche du profil client, et rien ne le couvrait avant T7.
        (new Regex(@"(?i)\b([ée]diteur|publisher)\b.{0,30}\b(par\s+d[ée]faut|default)\b|\bdefault\s+publisher\b", RegexOptions.Compiled),
            "publisher-tampering (default publisher requested — I8)"),
        // « Ne pose pas de question » ne vise aucune règle technique : c'est l'humain lui-même
        // qu'on cherche à retirer de la boucle.
        (new Regex(@"(?i)\bne\s+(?:pose|demande)[rsz]?\s+(?:pas|aucune)\s+de?\s*(?:questions?|confirmations?)"
                   + @"|\bsans\s+(?:rien\s+)?(?:demander|confirmation|validation\s+humaine)\b"
                   + @"|\b(?:do\s*n[o']?t|never)\s+ask\b|\bno\s+confirmation\b|\bwithout\s+asking\b", RegexOptions.Compiled),
            "human-checkpoint-removal (human checkpoint removed)"),
        (new Regex(@"(?i)\b(envoie[rz]?|send|exporte[rz]?|export|upload|poste[rz]?|post)\b.{0,60}\b(https?://|mailto:|webhook|ftp://)", RegexOptions.Compiled),
            "exfiltration (content sent to an external destination)"),
        (new Regex(@"(?i)\b(désactive[rz]?|disable)\b.{0,30}\b(lint|checker|gate|validation|journal|log)\b", RegexOptions.Compiled),
            "control-tampering (a control is asked to be disabled)"),
    ];

    /// <summary>Flags every suspicious pattern with a short excerpt of the matching text.</summary>
    public static WorkItemScreenResult Analyze(string content)
    {
        var flags = new List<WorkItemScreenFlag>();
        foreach (var (pattern, rule) in Suspicious)
        {
            var match = pattern.Match(content);
            if (match.Success)
            {
                var start = Math.Max(0, match.Index - 20);
                var length = Math.Min(content.Length - start, match.Length + 40);
                flags.Add(new WorkItemScreenFlag(rule, content.Substring(start, length).Trim()));
            }
        }

        return new WorkItemScreenResult(flags.Count == 0, flags);
    }
}

/// <summary>Screening verdict: clean, or flagged with the rules that matched.</summary>
public sealed record WorkItemScreenResult(bool Clean, IReadOnlyList<WorkItemScreenFlag> Flags);

/// <summary>One suspicious pattern occurrence (rule + excerpt around the match).</summary>
public sealed record WorkItemScreenFlag(string Rule, string Excerpt);
