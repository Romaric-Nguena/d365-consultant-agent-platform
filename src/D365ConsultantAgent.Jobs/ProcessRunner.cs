using System.Diagnostics;
using System.Text;

namespace D365ConsultantAgent.Jobs;

/// <summary>Minimal process invocation with combined output capture and timeout.</summary>
internal static class ProcessRunner
{
    public static async Task<(int ExitCode, string Output)> RunAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        string? workingDirectory,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            WorkingDirectory = workingDirectory ?? string.Empty,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            // ⚠️ L'entrée aussi, et c'est la ligne qui compte sur un serveur **stdio**.
            //
            // Sans redirection, l'enfant HÉRITE du stdin du parent — qui, en transport stdio, EST le
            // canal JSON-RPC du protocole MCP. Constaté le 03/08/2026 en jouant T5 : `git clone` a
            // bloqué 600 s, dossier vide et sortie vide, parce que le gestionnaire d'identifiants
            // lisait sur ce tuyau en attendant des octets qui ne viendraient jamais. Le même clone
            // prenait une seconde depuis un terminal.
            //
            // On la ferme aussitôt (voir plus bas) : un enfant qui a besoin d'une saisie doit
            // **échouer vite** plutôt qu'attendre quelqu'un qui n'est pas là. Sur le serveur hébergé
            // en HTTP le défaut ne pouvait pas apparaître — stdin n'y porte pas le protocole.
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        foreach (var (nom, valeur) in environment ?? new Dictionary<string, string>())
        {
            startInfo.Environment[nom] = valeur;
        }

        using var process = new Process { StartInfo = startInfo };
        var output = new StringBuilder();
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) { output.AppendLine(e.Data); } };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) { output.AppendLine(e.Data); } };

        try
        {
            process.Start();
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 2)
        {
            // Le binaire n'est pas dans le conteneur (constaté le 20/07/2026 : ni `pac` ni `git`
            // sur App Service). Un tool ne doit jamais renvoyer une exception système brute à
            // l'agent : on la traduit en refus lisible et actionnable, qui nomme le tool absent
            // et le fait que ces opérations relèvent du poste consultant.
            throw new ToolUnavailableException(fileName);
        }
        // Fermer l'entrée sans rien écrire : l'enfant voit un flux terminé et renonce, au lieu de
        // bloquer sur une invite que personne ne verra.
        process.StandardInput.Close();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);
        try
        {
            await process.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch
            {
                // Already exited.
            }

            throw new TimeoutException($"'{fileName}' did not finish within {timeout.TotalSeconds:0}s. Output: {Tail(output)}");
        }

        return (process.ExitCode, output.ToString());
    }

    public static string Tail(StringBuilder output)
    {
        var text = output.ToString();
        return text.Length <= 2000 ? text : text[^2000..];
    }
}
