using System.ComponentModel;
using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace D365ConsultantAgent.Mcp.Tools;

[McpServerToolType]
public sealed class CheckerTools
{
    private readonly ISolutionCheckerService _checker;
    private readonly IRunLifecycleService? _runs;

    public CheckerTools(ISolutionCheckerService checker, IRunLifecycleService? runs = null)
    {
        _checker = checker;
        _runs = runs;
    }

    [McpServerTool(Name = "run_solution_checker")]
    [Description("Runs the Power Apps Solution Checker on the run's FIX. Critical/high issues block the delivery; the full SARIF report is archived as an artifact. Requires an approved plan (runId + planHash).")]
    public async Task<SolutionCheckResult> RunAsync(
        [Description("Run id (GUID) returned by start_run.")] string runId,
        [Description("SHA-256 hash of the approved plan (checked by the write gate).")] string planHash,
        CancellationToken cancellationToken = default)
    {
        if (!Guid.TryParse(runId, out var id))
        {
            throw new McpException($"'{runId}' is not a valid run id (GUID expected).");
        }

        try
        {
            var resultat = await _checker.RunCheckAsync(id, cancellationToken);

            // Le controle qualite a tourne : le run est en phase Quality, qu'il soit passe ou non
            // (#47). Un verdict d'echec fait partie de la qualite, il ne la precede pas.
            if (_runs is not null)
            {
                await RunProgress.AdvanceAsync(_runs, id, RunState.Quality, cancellationToken);
            }

            return resultat;
        }
        catch (Exception ex) when (ex is RunNotFoundException
            or InvalidOperationException
            or DataverseGatewayException
            or TimeoutException)
        {
            throw new McpException(ex.Message);
        }
    }
}
