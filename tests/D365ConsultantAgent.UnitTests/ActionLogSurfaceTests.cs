using D365ConsultantAgent.Core.Abstractions;
using FluentAssertions;

namespace D365ConsultantAgent.UnitTests;

/// <summary>
/// F-002 acceptance criterion: the action log is append-only — its contract must not
/// expose any update or delete operation (invariant I5).
/// </summary>
public class ActionLogSurfaceTests
{
    /// <summary>
    /// Le 30/07/2026, ce test est tombe en ajoutant une methode de LECTURE (#56). Il comptait les
    /// methodes, ce qui n'etait qu'un proxy de l'intention : ce que I5 interdit, c'est de modifier
    /// ou d'effacer une entree, pas d'en lire davantage. Compter aurait force a choisir entre
    /// enrichir la lecture et garder un test vert — un mauvais dilemme, fabrique par le test.
    /// </summary>
    [Fact]
    public void IActionLogStore_exposes_no_update_or_delete()
    {
        var methodNames = typeof(IActionLogStore).GetMethods().Select(m => m.Name).ToArray();

        methodNames.Should().Contain("AppendAsync", "ajouter reste le seul geste d'ecriture");
        methodNames.Should().NotContain(n =>
            n.StartsWith("Update", StringComparison.OrdinalIgnoreCase)
            || n.StartsWith("Delete", StringComparison.OrdinalIgnoreCase)
            || n.StartsWith("Remove", StringComparison.OrdinalIgnoreCase)
            || n.StartsWith("Purge", StringComparison.OrdinalIgnoreCase)
            || n.StartsWith("Clear", StringComparison.OrdinalIgnoreCase));
    }
}
