using D365ConsultantAgent.Mcp.Tools;
using FluentAssertions;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>
/// #89. Le serveur hébergé annonçait <c>create_plugin_branch</c>, <c>commit_files</c> et
/// <c>build_plugin</c> alors qu'il n'a ni git ni SDK. Un consultant ayant les DEUX connecteurs voit
/// chaque nom en double ; son agent a pris la version hébergée, reçu « git is unavailable », et en a
/// conclu qu'il fallait passer par des commandes git manuelles — hors gouvernance.
///
/// <para>La règle testée ici est celle que le mode runner applique depuis le 30/07 : n'annoncer que
/// ce qu'on sait faire. Elle n'avait jamais été rendue symétrique.</para>
/// </summary>
public class HostedToolSurfaceTests
{
    [Fact]
    public void La_famille_couverte_est_celle_qui_exige_une_copie_de_travail()
    {
        LocalWorkToolGate.ToolNames.Should().BeEquivalentTo(
            "create_plugin_branch", "scaffold_plugin", "scaffold_webresource",
            "commit_files", "build_plugin", "run_unit_tests", "unpack_to_git",
            // #102 : oublie le 11/08, paye le 15/08. `deploy_plugin` COMPILE avant d'enregistrer,
            // donc sa promesse est intenable sur un hote sans git ni SDK.
            "deploy_plugin");
    }

    [Fact]
    public void Le_refus_de_deploy_plugin_donne_la_marche_a_suivre_EN_DEUX_TEMPS()
    {
        // #102. Ici, « appelez le meme tool sur le runner » serait FAUX : le runner n'expose pas
        // deploy_plugin, et il ne le peut pas — enregistrer une assembly exige le secret Dataverse
        // du client, que le poste n'a pas. Le refus doit donc nommer les deux etapes et les deux
        // machines, sans quoi le consultant cherche une solution qui n'existe pas.
        var refus = LocalWorkToolGate.Refusal("deploy_plugin");

        refus.Should().Contain("build_plugin", "l'assembly se compile sur le poste");
        refus.Should().Contain("upsert_plugin_assembly", "et s'enregistre ici, depuis l'artefact");
        refus.Should().Contain("artifactRef", "c'est ce qui relie les deux etapes");
        refus.Should().Contain("Dataverse secret", "et voila pourquoi la separation existe");
        refus.Should().NotContain("The SAME tool exists",
            "ce serait faux : le runner n'expose pas deploy_plugin");
    }

    [Fact]
    public void Les_ecritures_Dataverse_ne_sont_PAS_couvertes()
    {
        // Le serveur hébergé déploie et enregistre : ces tools-là marchent très bien sans git, et
        // les cacher couperait la moitié utile du connecteur.
        LocalWorkToolGate.ToolNames.Should().NotContain("upsert_plugin_assembly")
            .And.NotContain("register_step")
            .And.NotContain("create_fix_solution")
            .And.NotContain("get_server_info", "c'est lui qui DIT ce que l'hôte sait faire");
    }

    [Fact]
    public void Le_refus_nomme_le_remede_pas_seulement_la_cause()
    {
        // Le défaut n'était pas l'échec, c'était le message : « git is unavailable » décrit ce qui
        // manque à la machine et laisse l'agent inventer un contournement.
        var refus = LocalWorkToolGate.Refusal("build_plugin");

        refus.Should().Contain("build_plugin");
        refus.Should().Contain("d365agent-runner", "l'agent doit savoir OÙ appeler le même tool");
        refus.Should().Contain("audit journal",
            "et savoir pourquoi un git lancé à la main n'est pas une solution de repli");
    }
}
