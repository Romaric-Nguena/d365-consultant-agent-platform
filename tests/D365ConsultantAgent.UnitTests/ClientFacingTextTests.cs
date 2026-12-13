using System.Text.RegularExpressions;
using FluentAssertions;

namespace D365ConsultantAgent.UnitTests;

/// <summary>
/// #178 — rien de ce que le produit écrit chez le client ne doit être en français.
///
/// <para>Un message de commit part dans le dépôt du client et y reste pour toujours : on ne réécrit
/// pas l'historique de quelqu'un d'autre. Le 28/08/2026, une capture du dépôt Contoso montrait
/// <c>« D365ConsultantAgent: ignorer les sorties de compilation (bin/obj) »</c> au milieu de messages anglais,
/// dans un dépôt dont tout le reste est en anglais.</para>
///
/// <para>C'est la même famille que #173, où l'écran d'action critique répondait en français dans une
/// surface anglaise — sauf qu'ici la trace est <b>permanente et chez le client</b>. Ce test balaie
/// les littéraux destinés à sortir du produit plutôt que d'attendre la prochaine capture.</para>
/// </summary>
public class ClientFacingTextTests
{
    /// <summary>Les fichiers qui écrivent chez le client : commits, PR, commentaires de ticket.</summary>
    private static readonly string[] Fichiers =
    [
        @"src\D365ConsultantAgent.Jobs\PluginPipeline.cs",
        @"src\D365ConsultantAgent.Jobs\DeliveryReportService.cs",
        @"src\D365ConsultantAgent.Jobs\GitWorkTracker.cs",
    ];

    /// <summary>
    /// Mots français fréquents dans ce dépôt. On cherche des mots entiers : « pas » attraperait
    /// « path », et un test qui crie au loup n'est plus lu (#118).
    /// </summary>
    private static readonly Regex Francais = new(
        @"\b(ignorer|sorties|compilation|livraison|rapport|fichier|fichiers|dépôt|depot|branche|"
        + @"écriture|ecriture|lecture|erreur|échec|echec|réussi|reussi|aucun|aucune|"
        + @"chaque|toutes|celui|celle|ceux)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Les littéraux d'une ligne, hors commentaires — un commentaire reste en français.</summary>
    private static readonly Regex Litteral = new(@"""([^""\\]|\\.){4,}""", RegexOptions.Compiled);

    /// <summary>Les trous d'une chaîne interpolée : ils portent du code, pas de la prose.</summary>
    private static readonly Regex Interpolation = new(@"\{[^{}]*\}", RegexOptions.Compiled);

    private static string Racine()
    {
        var repertoire = new DirectoryInfo(AppContext.BaseDirectory);
        while (repertoire is not null && !Directory.Exists(Path.Combine(repertoire.FullName, "src")))
        {
            repertoire = repertoire.Parent;
        }

        return repertoire?.FullName ?? throw new DirectoryNotFoundException("Racine du dépôt introuvable.");
    }

    [Fact]
    public void Aucun_texte_ecrit_chez_le_client_n_est_en_francais()
    {
        var racine = Racine();
        var coupables = new List<string>();

        foreach (var relatif in Fichiers)
        {
            var chemin = Path.Combine(racine, relatif);
            if (!File.Exists(chemin))
            {
                continue;
            }

            var lignes = File.ReadAllLines(chemin);
            for (var i = 0; i < lignes.Length; i++)
            {
                var ligne = lignes[i].TrimStart();
                if (ligne.StartsWith("//") || ligne.StartsWith("///") || ligne.StartsWith("*"))
                {
                    continue;
                }

                foreach (Match litteral in Litteral.Matches(lignes[i]))
                {
                    // Les trous d'interpolation portent des noms de VARIABLES, pas de la prose :
                    // `{depot}` dans une URL n'est pas du français. Première version du test,
                    // corrigée le 28/08 — un test qui crie au loup finit ignoré (#118).
                    var prose = Interpolation.Replace(litteral.Value, " ");
                    if (Francais.IsMatch(prose))
                    {
                        coupables.Add($"{Path.GetFileName(relatif)}:{i + 1} {litteral.Value}");
                    }
                }
            }
        }

        coupables.Should().BeEmpty(
            "ce que le produit écrit dans le dépôt d'un client y reste pour toujours (#178)");
    }

    [Fact]
    public void Le_message_du_gitignore_est_en_anglais()
    {
        // Le cas exact du 28/08, figé : c'est celui qu'on a vu partir chez un client.
        var chemin = Path.Combine(Racine(), "src", "D365ConsultantAgent.Jobs", "PluginPipeline.cs");
        var contenu = File.ReadAllText(chemin);

        contenu.Should().Contain("D365ConsultantAgent: ignore build output (bin/obj)");
        contenu.Should().NotContain("\"D365ConsultantAgent: ignorer");
    }
}
