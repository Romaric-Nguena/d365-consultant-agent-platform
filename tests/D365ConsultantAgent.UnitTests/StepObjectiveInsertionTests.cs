using D365ConsultantAgent.Jobs;
using FluentAssertions;

namespace D365ConsultantAgent.UnitTests;

/// <summary>
/// L'ajout d'un <b>second</b> objectif à une étape qui existe déjà.
///
/// <para>C'est le cas qui décide si la structure tient dans trois ans. Le premier objectif est
/// facile : on écrit le fichier. Le second est le vrai sujet — soit il rejoint le corps de l'étape
/// existante, soit on retombe sur une étape par objectif, avec dix invocations du pipeline à chaque
/// écriture et un ordre d'exécution confié à un <i>rank</i> invisible.</para>
///
/// <para>L'insertion est volontairement <b>littérale</b> : on reconnaît la liste ou on ne la
/// reconnaît pas. Modifier du code client au jugé serait pire que ne rien faire — quand la forme
/// échappe, le consultant reçoit la ligne exacte à poser lui-même.</para>
/// </summary>
public class StepObjectiveInsertionTests
{
    private const string Etape = """
        using Contoso.Plugins.Services.contoso_expense;

        namespace Contoso.Plugins.contoso_expense
        {
            public class PostUpdate : PluginBase
            {
                protected override void ExecutePlugin(PluginContext context)
                {
                    new RecalculateReportTotal(context).Execute();
                }
            }
        }
        """;

    [Fact]
    public void A_second_objective_joins_the_existing_list()
    {
        var resultat = PluginPipeline.InsertObjective(Etape, "SyncVatExemption");

        resultat.Should().NotBeNull();
        resultat.Should().Contain("new RecalculateReportTotal(context).Execute();", "le premier objectif reste");
        resultat.Should().Contain("new SyncVatExemption(context).Execute();");
    }

    [Fact]
    public void The_new_objective_runs_last()
    {
        // L'ordre est celui du code, et il compte : un objectif ajouté doit s'exécuter APRÈS ceux
        // qui existaient, comme un nouveau ticket s'ajoute au comportement en place.
        var resultat = PluginPipeline.InsertObjective(Etape, "SyncVatExemption")!;

        resultat.IndexOf("SyncVatExemption", StringComparison.Ordinal)
            .Should().BeGreaterThan(resultat.IndexOf("RecalculateReportTotal", StringComparison.Ordinal));
    }

    [Fact]
    public void The_indentation_of_the_list_is_preserved()
    {
        // #85. Ce test existait — et passait sur du code casse : il cherchait 12 espaces avec un
        // Contain, or la ligne inseree en portait 28. Un fragment d'indentation se trouve TOUJOURS
        // a l'interieur d'une indentation plus longue. On compare donc la ligne ENTIERE.
        var lignes = PluginPipeline.InsertObjective(Etape, "SyncVatExemption")!
            .Split('\n').Select(l => l.TrimEnd('\r')).ToList();

        var ajoutee = lignes.Single(l => l.Contains("SyncVatExemption", StringComparison.Ordinal));
        var existante = lignes.Single(l => l.Contains("RecalculateReportTotal", StringComparison.Ordinal));

        ajoutee.Should().Be(existante.Replace("RecalculateReportTotal", "SyncVatExemption"),
            "la ligne ajoutee doit etre indentee EXACTEMENT comme celle qu'elle rejoint");
    }

    [Fact]
    public void L_accolade_fermante_garde_son_indentation()
    {
        // L'autre moitie du meme defaut : poussee derriere le retour a la ligne, elle se retrouvait
        // colonne zero. Le fichier compile, et il a l'air abandonne.
        var lignes = PluginPipeline.InsertObjective(Etape, "SyncVatExemption")!
            .Split('\n').Select(l => l.TrimEnd('\r')).ToList();

        var indexAjoutee = lignes.FindIndex(l => l.Contains("SyncVatExemption", StringComparison.Ordinal));
        var accoladeAvant = Etape.Split('\n').Select(l => l.TrimEnd('\r')).First(l => l.Trim() == "}");
        lignes[indexAjoutee + 1].Should().Be(accoladeAvant,
            "l'accolade du corps d'ExecutePlugin garde exactement l'indentation qu'elle avait");
    }

    [Fact]
    public void Le_fichier_reste_ligne_pour_ligne_celui_d_avant_plus_UNE()
    {
        // La garantie la plus large : rien d'autre n'a bouge dans le fichier.
        var avant = Etape.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        var apres = PluginPipeline.InsertObjective(Etape, "SyncVatExemption")!
            .Split('\n').Select(l => l.TrimEnd('\r')).ToList();

        apres.Should().HaveCount(avant.Count + 1);
        apres.Where(l => !l.Contains("SyncVatExemption", StringComparison.Ordinal))
            .Should().Equal(avant, "aucune autre ligne n'est touchee");
    }

    [Fact]
    public void Replaying_a_ticket_does_not_duplicate_the_objective()
    {
        // Rejeu : un ticket qu'on relance ne doit pas inscrire deux fois le même objectif, sinon la
        // règle métier s'exécuterait deux fois par écriture.
        var resultat = PluginPipeline.InsertObjective(Etape, "RecalculateReportTotal");

        resultat.Should().Be(Etape);
    }

    [Fact]
    public void An_unrecognised_list_is_left_untouched()
    {
        // Le consultant a remanié sa classe : on ne devine pas. Rendre null déclenche le message qui
        // lui donne la ligne exacte à poser — c'est moins confortable, et infiniment moins risqué
        // que de réécrire du code qu'on ne comprend pas.
        const string remanie = """
            public class PostUpdate : PluginBase
            {
                protected override void Execute(PluginContext context) => Composer();
            }
            """;

        PluginPipeline.InsertObjective(remanie, "SyncVatExemption").Should().BeNull();
    }

    [Fact]
    public void An_empty_list_accepts_the_first_objective()
    {
        const string vide = """
            protected override void ExecutePlugin(PluginContext context)
            {
            }
            """;

        PluginPipeline.InsertObjective(vide, "RecalculateReportTotal")
            .Should().NotBeNull().And.Subject.As<string>().Should().Contain("new RecalculateReportTotal(context).Execute();");
    }
}
