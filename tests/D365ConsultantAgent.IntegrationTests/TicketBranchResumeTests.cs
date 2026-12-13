using System.Diagnostics;
using D365ConsultantAgent.Jobs;
using FluentAssertions;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>
/// #65 — la copie de travail d'un ticket se <b>reprend</b>, elle ne se recrée pas.
///
/// <para><b>Le défaut.</b> Constaté le 03/08/2026 en décrivant le parcours d'un consultant qui
/// ouvre un plugin existant dans Visual Studio. Deux gestes étaient confondus : <i>rafraîchir</i>
/// une copie et <i>la ramener de force à un état connu</i>. Le pipeline faisait le second à chaque
/// appel de tool — <c>reset --hard origin/&lt;source&gt;</c> — donc enchaîner <c>scaffold</c>,
/// <c>commit_files</c> et <c>build_plugin</c> effaçait l'étape précédente. Et depuis que le code
/// est poussé vers le dépôt du client, cela effaçait aussi les commits qu'un consultant venait de
/// publier depuis son poste.</para>
///
/// <para><b>Pourquoi c'était muet.</b> Le dépôt d'essai était <b>vierge</b>. Sans <c>origin/main</c>
/// le recalage ne s'exécutait pas : la tolérance ajoutée pour le dépôt vide masquait exactement le
/// chemin fautif. Aucun des 576 tests ne parcourait deux tools de suite sur un dépôt ayant de
/// l'historique — c'est cette absence-là qu'on comble ici, avec du vrai git.</para>
///
/// <para>Ces tests utilisent <see cref="GitCliSnapshotWriter"/> tel quel, sur de vrais dépôts : la
/// propriété testée est une <b>sémantique de git</b>, et une doublure ne prouverait que ma lecture
/// de git — pas le comportement de git.</para>
/// </summary>
public class TicketBranchResumeTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "d365agent-branches", Guid.NewGuid().ToString("N"));
    private readonly GitCliSnapshotWriter _git = new();

    private string Path_(params string[] parts) => System.IO.Path.Combine([_root, .. parts]);

    /// <summary>Le test lance git lui-même : <c>ProcessRunner</c> est interne, et on n'élargit pas
    /// la visibilité du code de production pour l'agrément d'un test.</summary>
    private static string Git(string cwd, params string[] args)
    {
        var info = new ProcessStartInfo("git") { WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args)
        {
            info.ArgumentList.Add(a);
        }

        using var process = Process.Start(info)!;
        var sortie = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        process.WaitForExit();
        process.ExitCode.Should().Be(0, "git {0} a échoué : {1}", string.Join(' ', args), sortie);
        return sortie.Trim();
    }

    /// <summary><c>symbolic-ref</c> et non <c>rev-parse HEAD</c> : sur un dépôt vierge la branche
    /// existe alors que HEAD ne pointe encore sur aucun commit, et <c>rev-parse</c> y échoue.</summary>
    private static string BrancheCourante(string repo) => Git(repo, "symbolic-ref", "--short", "HEAD");

    /// <summary>Un « distant » et une copie qui en vient — la situation réelle d'un poste consultant.</summary>
    private (string Remote, string Local) Depots()
    {
        var remote = Path_("remote");
        var local = Path_("local");
        Directory.CreateDirectory(remote);

        Git(_root, "init", "--bare", "--initial-branch=main", remote);
        Git(_root, "clone", remote, local);
        Git(local, "config", "user.email", "test@d365agent.local");
        Git(local, "config", "user.name", "D365ConsultantAgent Test");

        File.WriteAllText(System.IO.Path.Combine(local, "README.md"), "socle du client");
        Git(local, "add", "-A");
        Git(local, "commit", "-m", "socle");
        Git(local, "push", "-u", "origin", "main");

        return (remote, local);
    }

    [Fact]
    public async Task Reopening_a_ticket_keeps_what_its_branch_already_carries()
    {
        // Le cas du consultant : il a poussé depuis Visual Studio, puis relance un tool D365ConsultantAgent.
        var (_, local) = Depots();

        await _git.CheckoutTicketBranchAsync(local, "plugins/999");
        File.WriteAllText(System.IO.Path.Combine(local, "Plugin.cs"), "// le travail du consultant");
        Git(local, "add", "-A");
        Git(local, "commit", "-m", "travail poussé depuis Visual Studio");
        Git(local, "push", "-u", "origin", "plugins/999");

        // Ce que faisait le pipeline entre deux tools : repartir de la branche source.
        Git(local, "checkout", "main");

        await _git.CheckoutTicketBranchAsync(local, "plugins/999");

        File.Exists(System.IO.Path.Combine(local, "Plugin.cs"))
            .Should().BeTrue("rouvrir un ticket doit reprendre sa branche, pas la recréer");
    }

    [Fact]
    public async Task A_commit_not_yet_pushed_survives_the_next_tool()
    {
        // Entre `commit_files` et `build_plugin`, le commit n'est pas encore chez le client.
        // C'est l'état le plus fragile : rien ne permettrait de le retrouver s'il était écrasé.
        var (_, local) = Depots();

        await _git.CheckoutTicketBranchAsync(local, "plugins/998");
        File.WriteAllText(System.IO.Path.Combine(local, "Service.cs"), "// commit_files");
        Git(local, "add", "-A");
        Git(local, "commit", "-m", "logique métier");

        await _git.CheckoutTicketBranchAsync(local, "plugins/998");

        File.Exists(System.IO.Path.Combine(local, "Service.cs"))
            .Should().BeTrue("le commit local n'est nulle part ailleurs : l'écraser le perdrait définitivement");
    }

    [Fact]
    public async Task A_local_commit_on_a_pushed_branch_is_not_reset_away()
    {
        // Le cas que le premier correctif ratait encore, et que le reflog a revele le 03/08 :
        // `checkout -B <branche> origin/<branche>` RECALE la branche locale sur le distant. Tant
        // que la branche n'etait jamais poussee le test passait — parce que la remise a zero ne
        // s'executait pas. Elle s'execute des que la branche existe chez le client.
        //
        // Situation reelle : `commit_files` commite, la poussee echoue (reseau, droits) — elle est
        // deliberement non bloquante. Le commit n'existe alors QUE dans la copie.
        var (_, local) = Depots();

        await _git.CheckoutTicketBranchAsync(local, "plugins/995");
        File.WriteAllText(System.IO.Path.Combine(local, "Etape1.cs"), "// poussé");
        Git(local, "add", "-A");
        Git(local, "commit", "-m", "étape poussée");
        Git(local, "push", "-u", "origin", "plugins/995");

        File.WriteAllText(System.IO.Path.Combine(local, "Etape2.cs"), "// pas encore poussé");
        Git(local, "add", "-A");
        Git(local, "commit", "-m", "étape dont la poussée a échoué");

        await _git.CheckoutTicketBranchAsync(local, "plugins/995");

        File.Exists(System.IO.Path.Combine(local, "Etape2.cs"))
            .Should().BeTrue("un commit que le distant n'a pas est irrécupérable : on ne le recale jamais");
    }

    [Fact]
    public async Task A_copy_left_behind_catches_up_with_what_was_pushed()
    {
        // L'autre moitié, et la raison d'être du rattrapage : le consultant travaille dans SA copie
        // Visual Studio, D365ConsultantAgent a la sienne. Il pousse, puis appelle un tool. Compiler la copie
        // en retard rendrait une assembly plausible et périmée — le même genre de faux succès.
        var (remote, local) = Depots();

        await _git.CheckoutTicketBranchAsync(local, "plugins/994");
        Git(local, "push", "-u", "origin", "plugins/994");

        var visualStudio = Path_("poste-consultant");
        Git(_root, "clone", "--branch", "plugins/994", remote, visualStudio);
        Git(visualStudio, "config", "user.email", "consultant@d365agent.local");
        Git(visualStudio, "config", "user.name", "Consultant");
        File.WriteAllText(System.IO.Path.Combine(visualStudio, "Correction.cs"), "// écrit dans Visual Studio");
        Git(visualStudio, "add", "-A");
        Git(visualStudio, "commit", "-m", "correction faite dans Visual Studio");
        Git(visualStudio, "push");

        Git(local, "checkout", "main");
        Git(local, "fetch", "origin");

        await _git.CheckoutTicketBranchAsync(local, "plugins/994");

        File.Exists(System.IO.Path.Combine(local, "Correction.cs"))
            .Should().BeTrue("sans rattrapage, D365ConsultantAgent compilerait du code que le consultant a déjà remplacé");
    }

    [Fact]
    public async Task A_new_ticket_branch_starts_from_the_current_state()
    {
        // L'autre moitié du contrat : quand la branche n'existe pas, on la crée bel et bien.
        var (_, local) = Depots();

        await _git.CheckoutTicketBranchAsync(local, "plugins/997");

        BrancheCourante(local).Should().Be("plugins/997");
        File.Exists(System.IO.Path.Combine(local, "README.md")).Should().BeTrue("elle part du socle du client");
    }

    [Fact]
    public async Task An_empty_repository_does_not_block_the_first_plugin()
    {
        // Le dépôt de livraison d'un nouveau client est vierge : aucune branche, aucun commit.
        var vide = Path_("vierge");
        Directory.CreateDirectory(vide);
        Git(_root, "init", "--initial-branch=main", vide);

        await _git.CheckoutTicketBranchAsync(vide, "plugins/996");

        BrancheCourante(vide).Should().Be("plugins/996");
    }

    [Fact]
    public async Task Modified_build_outputs_never_block_a_ticket_branch()
    {
        // Une copie de travail qui compile a TOUJOURS des bin/ et obj/ modifiés. Tant qu'ils étaient
        // suivis par git, changer de branche échouait — « Your local changes would be overwritten ».
        // Constaté le 03/08/2026 en reprenant une branche poussée depuis le poste d'un consultant.
        var (_, local) = Depots();

        await _git.CheckoutTicketBranchAsync(local, "plugins/993");
        Directory.CreateDirectory(System.IO.Path.Combine(local, "src", "bin", "Release"));
        File.WriteAllText(System.IO.Path.Combine(local, "src", "bin", "Release", "P.dll"), "v1");
        Git(local, "add", "-A");
        Git(local, "commit", "-m", "avant #69 : les sorties étaient suivies");
        Git(local, "checkout", "main");

        // La compilation a régénéré l'assembly : le fichier suivi diffère de ce qui est commité.
        // (git a supprimé le dossier en revenant sur main — la compilation le recrée, nous aussi.)
        Directory.CreateDirectory(System.IO.Path.Combine(local, "src", "bin", "Release"));
        File.WriteAllText(System.IO.Path.Combine(local, "src", "bin", "Release", "P.dll"), "recompilé");

        await _git.CheckoutTicketBranchAsync(local, "plugins/993");

        BrancheCourante(local).Should().Be("plugins/993", "une sortie de compilation est jetable et régénérée");
    }

    [Fact]
    public async Task Build_outputs_do_not_block_a_branch_created_from_the_remote_either()
    {
        // Le premier correctif ne couvrait que la REPRISE d'une branche locale. L'echec est revenu
        // tel quel sur la CREATION depuis le distant — c'est-a-dire le cas le plus frequent : la
        // branche d'un ticket neuf, poussee depuis le poste d'un consultant. Constate le 03/08/2026
        // en jouant T5b, apres avoir cru le probleme resolu.
        var (remote, local) = Depots();

        await _git.CheckoutTicketBranchAsync(local, "plugins/991");
        Directory.CreateDirectory(System.IO.Path.Combine(local, "src", "bin", "Release"));
        File.WriteAllText(System.IO.Path.Combine(local, "src", "bin", "Release", "P.dll"), "v1");
        Git(local, "add", "-A");
        Git(local, "commit", "-m", "sorties suivies");
        Git(local, "push", "-u", "origin", "plugins/991");

        // Une autre copie, qui n'a jamais vu cette branche : elle devra la creer depuis le distant.
        var autre = Path_("autre-copie");
        Git(_root, "clone", remote, autre);
        Directory.CreateDirectory(System.IO.Path.Combine(autre, "src", "bin", "Release"));
        File.WriteAllText(System.IO.Path.Combine(autre, "src", "bin", "Release", "P.dll"), "compile ici");

        await _git.CheckoutTicketBranchAsync(autre, "plugins/991");

        BrancheCourante(autre).Should().Be("plugins/991");
    }

    [Fact]
    public async Task A_modified_source_file_still_blocks_the_switch()
    {
        // Le pendant, et c'est lui qui donne sa valeur au précédent : la tolérance s'arrête au code.
        // L'élargir reprendrait d'une main la garantie de #65 donnée de l'autre.
        var (_, local) = Depots();

        await _git.CheckoutTicketBranchAsync(local, "plugins/992");
        File.WriteAllText(System.IO.Path.Combine(local, "Service.cs"), "// version de la branche");
        Git(local, "add", "-A");
        Git(local, "commit", "-m", "code du ticket");
        Git(local, "checkout", "main");

        File.WriteAllText(System.IO.Path.Combine(local, "Service.cs"), "// travail en cours, non commité");

        var act = () => _git.CheckoutTicketBranchAsync(local, "plugins/992");

        await act.Should().ThrowAsync<InvalidOperationException>(
            "du code non commité ne se jette pas pour faire passer un changement de branche");
        File.ReadAllText(System.IO.Path.Combine(local, "Service.cs")).Should().Contain("travail en cours");
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        try
        {
            // git laisse des fichiers en lecture seule dans .git/objects.
            foreach (var f in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(f, FileAttributes.Normal);
            }

            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
