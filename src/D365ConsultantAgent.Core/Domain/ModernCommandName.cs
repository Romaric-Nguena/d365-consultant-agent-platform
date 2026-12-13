namespace D365ConsultantAgent.Core.Domain;

/// <summary>
/// Le nom unique d'une commande moderne (<c>appaction</c>), en un seul endroit.
///
/// <para><b>Pourquoi ce type existe (#158).</b> Jusqu'au 25/08/2026 nous écrivions un nom à trois
/// segments — <c>ffm_Submit!contoso_expensereport!0</c>. Le bouton fonctionnait, il partait dans la
/// solution, il s'exportait. Et <b>aucune interface Microsoft ne savait le modifier</b> : ni Ribbon
/// Workbench, qui lit le <c>RibbonDiffXml</c> du commanding classique, ni la liste des objets d'une
/// solution, qui n'affiche pas les App Actions, ni le concepteur de commandes, qui ne le listait
/// pas. Pour une TMA, livrer un composant que le client ne peut reprendre qu'avec notre outil est
/// disqualifiant.</para>
///
/// <para><b>Ce que la mesure a montré.</b> Un bouton créé <i>par le concepteur</i> sur la même table
/// porte cinq segments :</para>
/// <code>
/// contoso__SubmitTest!234939f1a2544075aec90e0a53184a7d!contoso_ExpenseTrackerTEST!contoso_expensereport!0
/// ffm_Submit!contoso_expensereport!0
/// </code>
/// <para>Les deux commandes ont le même <c>contextvalue</c> (la table) et le même emplacement, et
/// <c>list_command_buttons</c> rend les deux. La seule différence est le nom : le concepteur y
/// inscrit <b>le nom unique de l'application</b>, précédé d'un identifiant à 32 caractères. À
/// l'exécution la plateforme retrouve les commandes par table et emplacement, d'où notre bouton qui
/// s'affiche ; le concepteur, lui, liste les commandes <b>de la barre de l'application qu'il
/// édite</b> et les reconnaît par ce segment.</para>
///
/// <para><b>Ce qui est établi et ce qui ne l'est pas.</b> Le segment applicatif est établi : il est
/// présent chez le concepteur, absent chez nous, et c'est le seul écart structurel. Le segment à 32
/// caractères est <b>une hypothèse</b> — nous l'écrivons comme l'identifiant de l'application sans
/// tirets, ce qui correspond à sa forme, sans que nous l'ayons confirmé sur un second échantillon.
/// Le double tiret bas de <c>contoso__SubmitTest</c> reste <b>inexpliqué</b> : nous ne l'imitons
/// pas, faute de savoir ce qu'il encode, et parce qu'un nom unique est immuable une fois écrit —
/// copier un détail qu'on ne comprend pas coûte plus cher que de s'en tenir à ce qu'on sait.</para>
///
/// <para><b>Validation.</b> Cette forme n'est confirmée que le jour où le concepteur de commandes
/// liste un bouton que nous avons créé. Tant que ce n'est pas fait, le tool le dit dans son
/// résultat.</para>
/// </summary>
public static class ModernCommandName
{
    /// <summary>Le nom à trois segments d'avant #158, conservé pour lire l'existant.</summary>
    public static string Legacy(string prefix, string table, string label, int location) =>
        $"{prefix}_{Slug(label)}!{table}!{location}";

    /// <summary>
    /// Le nom à cinq segments, celui que le concepteur de commandes sait relire.
    /// </summary>
    public static string For(string prefix, Guid appId, string appUniqueName, string table, string label, int location)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prefix);
        ArgumentException.ThrowIfNullOrWhiteSpace(appUniqueName);
        ArgumentException.ThrowIfNullOrWhiteSpace(table);

        var slug = Slug(label);
        if (slug.Length == 0)
        {
            throw new ArgumentException("The button label carries no letter or digit to name it with.", nameof(label));
        }

        return $"{prefix}_{slug}!{appId:N}!{appUniqueName}!{table}!{location}";
    }

    /// <summary>Le nom unique de l'application porté par un nom à cinq segments, ou null.</summary>
    public static string? AppOf(string uniqueName)
    {
        var segments = (uniqueName ?? string.Empty).Split('!');
        return segments.Length == 5 ? segments[2] : null;
    }

    /// <summary>
    /// Ce nom est-il éditable dans le concepteur de commandes ? Faux pour les noms à trois segments,
    /// qui restent fonctionnels mais invisibles de toute interface Microsoft.
    /// </summary>
    public static bool IsDesignerVisible(string uniqueName) => AppOf(uniqueName) is not null;

    private static string Slug(string label) =>
        new((label ?? string.Empty).Where(char.IsLetterOrDigit).ToArray());
}
