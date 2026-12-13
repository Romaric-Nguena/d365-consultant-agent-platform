namespace D365ConsultantAgent.Jobs;

/// <summary>Une capacité du poste : ce qu'elle débloque, et ce qu'il faut installer si elle manque.</summary>
public sealed record RunnerCapability(string Name, bool Available, string Unlocks, string? HowToInstall);

/// <summary>
/// Ce que le poste courant sait faire (proposition #38).
///
/// <para>Jusqu'ici, l'absence d'un outil ne se découvrait qu'**au moment de l'appeler** :
/// <c>ProcessRunner</c> traduit bien « binaire absent » en refus lisible, mais après coup. Pour un
/// runner distribué à un consultant d'ESN tierce, c'est trop tard — il faut pouvoir répondre
/// « voici ce que ce poste peut faire, et ce qui manque » **avant** d'essayer. C'est aussi ce qui
/// évite à un agent de tenter un build voué à l'échec.</para>
///
/// <para>Les sondes sont volontairement pauvres : présence d'un exécutable dans le PATH, présence
/// d'un répertoire. Une détection fine (versions, compatibilité) serait fragile et donnerait une
/// fausse assurance ; l'échec réel reste tranché par <c>ProcessRunner</c>.</para>
/// </summary>
public static class RunnerCapabilities
{
    /// <summary>
    /// Répertoire des assemblies de référence .NET Framework 4.6.2, cible obligatoire d'un plugin
    /// Dataverse. Heuristique assumée : le paquet NuGet <c>Microsoft.NETFramework.ReferenceAssemblies</c>
    /// peut aussi les fournir, auquel cas le build passe alors que cette sonde dit « absent ».
    /// </summary>
    private const string Net462ReferenceAssemblies =
        @"C:\Program Files (x86)\Reference Assemblies\Microsoft\Framework\.NETFramework\v4.6.2";

    /// <summary>
    /// Cet hôte sait-il faire du git ? Question distincte de « un dépôt est-il déclaré ». Le
    /// serveur hébergé connaît le dépôt de livraison de chaque client et ne peut pourtant pas le
    /// cloner : son conteneur n'a ni <c>git</c> ni <c>pac</c>. Confondre les deux ferait tenter un
    /// clonage qui échoue, là où le serveur a une autre voie — pousser le rapport par l'API REST.
    /// </summary>
    public static bool HasGit => IsOnPath("git");

    public static IReadOnlyList<RunnerCapability> Probe(
        Func<string, bool>? isOnPath = null,
        Func<string, bool>? directoryExists = null)
    {
        var onPath = isOnPath ?? IsOnPath;
        var exists = directoryExists ?? Directory.Exists;

        return
        [
            new RunnerCapability(
                "dotnet",
                onPath("dotnet"),
                "building and testing plugins (build_plugin, run_unit_tests, deploy_plugin)",
                onPath("dotnet") ? null : "Install the .NET 8 SDK: https://dotnet.microsoft.com/download"),

            new RunnerCapability(
                "net462-reference-assemblies",
                exists(Net462ReferenceAssemblies),
                "the net462 target Dataverse plugins require",
                exists(Net462ReferenceAssemblies)
                    ? null
                    : "Install the .NET Framework 4.6.2 Developer Pack, or add the "
                      + "Microsoft.NETFramework.ReferenceAssemblies package to the plugin project."),

            new RunnerCapability(
                "git",
                onPath("git"),
                "ticket branch and commits on the client's source repository",
                onPath("git") ? null : "Install Git: https://git-scm.com/downloads"),

            new RunnerCapability(
                "pac",
                onPath("pac"),
                "solution snapshots (unpack_to_git) — optional, delivery goes through the pull request",
                onPath("pac") ? null : "Optional. Power Platform CLI: dotnet tool install --global Microsoft.PowerApps.CLI.Tool"),
        ];
    }

    /// <summary>
    /// Un exécutable est-il atteignable ? On parcourt le PATH plutôt que de lancer le programme :
    /// une sonde ne doit jamais avoir d'effet de bord sur le poste du consultant.
    /// </summary>
    private static bool IsOnPath(string executable)
    {
        var extensions = OperatingSystem.IsWindows()
            ? (Environment.GetEnvironmentVariable("PATHEXT") ?? ".EXE;.CMD;.BAT").Split(';', StringSplitOptions.RemoveEmptyEntries)
            : [string.Empty];

        return (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Any(directory => extensions.Any(extension =>
            {
                try
                {
                    return File.Exists(Path.Combine(directory.Trim(), executable + extension));
                }
                catch (ArgumentException)
                {
                    // Une entrée de PATH mal formée ne doit pas faire échouer le diagnostic entier.
                    return false;
                }
            }));
    }
}
