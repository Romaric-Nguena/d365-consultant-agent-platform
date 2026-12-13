namespace D365ConsultantAgent.Core.Domain;

/// <summary>
/// Le nom de la branche d'un ticket sur le dépôt de <b>code</b> du client, en un seul endroit —
/// tous les tools doivent viser la même, et le nom est visible par le client (#133).
///
/// <para><b>Pourquoi ce n'est plus <c>plugins/</c>.</b> Le nom était en dur à cinq endroits et
/// annonçait une famille de composants. Un ticket qui ne produit que du JavaScript — le cas du
/// ticket 209, le 22/08/2026 — atterrissait donc sur une branche nommée <c>plugins/209</c> dans le
/// dépôt du client. Ce qui vit ici, c'est le code que le client exécute : plug-in C# ou web
/// resource. La branche se nomme d'après le ticket, pas d'après ce qu'on a deviné qu'il
/// contiendrait.</para>
///
/// <para>Les branches <c>plugins/&lt;WI&gt;</c> déjà poussées ne sont pas renommées : elles portent
/// des commits réels, et un renommage silencieux dans le dépôt d'un client serait pire que
/// l'incohérence.</para>
/// </summary>
public static class TicketBranch
{
    /// <summary>Préfixe des branches de code. Le ticket suit.</summary>
    public const string Prefix = "code";

    /// <summary>La branche du ticket sur le dépôt de code.</summary>
    public static string For(string workItemId) => $"{Prefix}/{workItemId}";

    /// <summary>La branche du ticket sur le dépôt de code.</summary>
    public static string For(Run run) => For(run.WorkItemId);
}
