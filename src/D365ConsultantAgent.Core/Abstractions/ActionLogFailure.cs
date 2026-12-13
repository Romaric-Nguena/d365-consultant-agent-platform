using System.Text.Json;
using D365ConsultantAgent.Core.Domain;

namespace D365ConsultantAgent.Core.Abstractions;

/// <summary>
/// Journalisation d'une **panne technique** d'un tool d'écriture (invariant I5).
///
/// <para>Le journal ne consignait que les succès et les refus codés. Une panne — timeout, erreur
/// Dataverse, coupure réseau — ne laissait donc **aucune trace**. Constaté sur le run
/// <c>1275f7b3</c> : une colonne a bien été créée dans Dataverse, l'appel a ensuite échoué de façon
/// transitoire, et l'audit affirmait qu'elle n'avait jamais été créée alors qu'elle existait. En TMA
/// c'est le pire état possible : une modification non tracée dans l'environnement d'un client.</para>
///
/// <para>On ne peut pas savoir depuis ici si l'écriture a abouti — et on ne fait pas semblant :
/// l'entrée déclare le résultat <b>incertain</b> et demande une vérification. C'est ce qui rend le
/// journal digne de confiance : I5 sert à rendre compte de **tous** les appels, pas des seuls
/// appels réussis.</para>
/// </summary>
public static class ActionLogFailure
{
    /// <summary>
    /// Consigne l'échec puis laisse l'appelant relancer l'exception. Ne masque jamais l'erreur
    /// d'origine : si la journalisation elle-même échoue, c'est bien la panne initiale qui remonte.
    ///
    /// <para><b>Aucun jeton d'annulation en paramètre, et c'est délibéré (#126).</b> Le jeton de la
    /// requête ne doit PAS piloter l'écriture du journal : quand un client raccroche sur un appel
    /// lent, son jeton est annulé — or c'est exactement le moment où la trace compte le plus,
    /// puisque l'écriture Dataverse, elle, a pu aboutir. Journaliser avec ce jeton reviendrait à ne
    /// rien journaliser précisément dans le cas qu'on cherche à couvrir. Le délai reste borné pour
    /// ne pas retenir un thread sur une base indisponible.</para>
    /// </summary>
    public static async Task RecordAsync(
        IActionLogStore journal,
        IUsageRecorder usage,
        Run run,
        string toolName,
        Exception exception)
    {
        using var audit = new CancellationTokenSource(AuditWriteTimeout);

        // L'appelant a renoncé APRÈS l'envoi : la nuance mérite d'être dite, parce qu'elle change ce
        // qu'il faut aller vérifier. Une panne technique laisse une erreur côté plateforme ; un
        // abandon, lui, ne laisse rien du tout — le tool n'a simplement jamais rapporté.
        var abandonne = exception is OperationCanceledException;

        try
        {
            await journal.AppendAsync(new ActionLogEntry
            {
                RunId = run.Id,
                WorkItemId = run.WorkItemId,
                ToolName = toolName,
                Outcome = ActionOutcome.Error,
                PayloadJson = JsonSerializer.Serialize(new
                {
                    error = exception.GetType().Name,
                    reason = exception.Message,
                    applied = "unknown",
                    note = abandonne
                        ? "The caller gave up (disconnect or client-side timeout) AFTER the call was "
                            + "sent, so the tool never reported: the change may or may not exist in "
                            + "Dataverse. Check the component before retrying — a retry can land on "
                            + "an object that already exists."
                        : "The call failed after being sent: the change may or may not exist in "
                            + "Dataverse. Check the component before retrying — a retry can land on "
                            + "an object that already exists.",
                }),
            }, audit.Token);

            await usage.RecordAsync(
                UsageKind.WriteToolCall, 1, "call", run.Id, run.WorkItemId,
                $$"""{"tool":"{{toolName}}","outcome":"error"}""",
                audit.Token);
        }
        catch
        {
            // Le journal est indisponible : on ne transforme pas une panne d'écriture en panne de
            // journalisation. L'exception d'origine reste la vérité rendue à l'appelant. On avale
            // aussi l'annulation de `audit` : un journal qui dépasse son délai ne doit pas masquer
            // la panne qu'il essayait de consigner.
        }
    }

    /// <summary>
    /// Borne de l'écriture d'audit. Assez large pour laisser jouer la reprise sur incident de la
    /// base (#116 : 3 tentatives espacées de 5 s), assez courte pour ne pas retenir un thread.
    /// </summary>
    private static readonly TimeSpan AuditWriteTimeout = TimeSpan.FromSeconds(30);
}
