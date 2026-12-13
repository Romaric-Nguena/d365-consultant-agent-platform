using D365ConsultantAgent.Core.Abstractions;

namespace D365ConsultantAgent.Core.Domain;

/// <summary>
/// Ce qu'il faut dire pour qu'une lecture de traces maigre ne soit pas lue comme un verdict (F-708).
///
/// <para><b>Pourquoi c'est du domaine, et pas un détail de la passerelle.</b> La règle utile de ce
/// tool n'est pas « interroger <c>plugintracelog</c> » — c'est « ne jamais laisser une liste vide
/// passer pour une absence d'erreur ». Cette règle se teste sans Dataverse, et elle doit l'être :
/// c'est elle qui décide de ce qu'un agent conclura.</para>
/// </summary>
public static class PluginTraceDiagnostics
{
    /// <summary>Rétention plateforme : au-delà, un job système a supprimé les traces.</summary>
    public const int RetentionMinutes = 24 * 60;

    /// <summary>
    /// Plafond de charge par trace. Une trace de plugin bavard pèse des centaines de kilo-octets ;
    /// en rendre vingt intactes noierait la réponse. La coupe est assumée — et <b>annoncée</b>.
    /// </summary>
    public const int PayloadLimit = 8_000;

    /// <summary>Message rendu quand la journalisation est éteinte : il porte le geste, pas seulement le constat.</summary>
    public const string TracingOffDiagnostic =
        "Plug-in trace logging is OFF on this environment (the Dataverse default), so no trace exists "
        + "for ANY plugin — this is not evidence that the plugin did not fail. Turn it on in Power "
        + "Platform admin center > Environment > Settings > Product > Features > Plug-in trace log "
        + "(Exception or All), reproduce the error, then read again.";

    /// <summary>
    /// Coupe une charge trop longue en signalant la coupe. Tronquer en silence laisserait conclure
    /// « le plugin ne touche pas cette colonne » sur une trace amputée (leçon de la proposition #44).
    /// </summary>
    public static string? Truncate(string? value, out bool truncated)
    {
        truncated = value is not null && value.Length > PayloadLimit;
        return truncated ? value![..PayloadLimit] : value;
    }

    /// <summary>
    /// Le diagnostic à joindre au résultat, ou <c>null</c> quand la liste se suffit à elle-même.
    /// Chaque cas répond à une conclusion fausse qu'un agent tirerait autrement de la même réponse.
    /// </summary>
    public static string? Describe(PluginTraceSetting setting, PluginTraceQuery query, int found)
    {
        if (setting == PluginTraceSetting.Off)
        {
            return TracingOffDiagnostic;
        }

        if (setting == PluginTraceSetting.Unknown)
        {
            return "The environment's trace setting could not be read, so an empty result cannot be "
                + "told apart from tracing being switched off. Check the setting before concluding.";
        }

        if (setting == PluginTraceSetting.ExceptionsOnly && !query.OnlyErrors)
        {
            return "This environment only logs EXCEPTIONS: successful executions leave no trace, so an "
                + "empty result does not mean the plugin did not run.";
        }

        if (found > 0)
        {
            return null;
        }

        return query.SinceMinutes >= RetentionMinutes
            ? "No trace over the whole retention window. Dataverse deletes plug-in traces after 24 "
              + "hours, so an older failure is simply gone — reproduce it, then read again."
            : $"No trace in the last {query.SinceMinutes} minutes. Either the plugin did not run, or it "
              + "ran outside this window (traces are kept 24 hours) — widen sinceMinutes before concluding.";
    }
}
