namespace D365ConsultantAgent.Jobs;

/// <summary>
/// Un outil externe requis (`pac`, `dotnet`, `git`) n'est pas présent dans l'environnement
/// d'exécution. C'est le cas de l'instance **hébergée** (conteneur App Service) : les opérations
/// qui reposent sur ces binaires — Solution Checker, snapshots Git, build/test/déploiement de
/// plugin — relèvent du **poste consultant**. Message pensé pour être lu par l'agent et le
/// consultant, jamais une exception système brute.
/// </summary>
public sealed class ToolUnavailableException(string executable) : Exception(
    $"The '{executable}' command is not available on this D365ConsultantAgent instance. Operations that "
    + $"rely on it (Solution Checker, Git snapshots, plugin build/test/deploy) run on the "
    + $"consultant workstation, not on the hosted server. Run this step from a local D365ConsultantAgent "
    + $"instance, or deliver the rest of the change and note the check as pending.")
{
    public string Executable { get; } = executable;
}
