using D365ConsultantAgent.Dataverse;
using FluentAssertions;
using Microsoft.Xrm.Sdk;

namespace D365ConsultantAgent.UnitTests;

/// <summary>
/// Trouvé le 29/07/2026 en jouant le ticket T2 sur l'environnement réel : le contrôle de
/// dépendances échouait sur
/// <c>Unable to cast object of type 'System.Guid' to type 'Microsoft.Xrm.Sdk.EntityReference'</c>.
///
/// <para><c>RetrieveMissingDependencies</c> type <c>requiredcomponentbasesolutionid</c> de deux
/// façons selon les lignes : le plus souvent une <see cref="EntityReference"/>, parfois un
/// <see cref="Guid"/> nu. Le code n'en lisait qu'une, donc une FIX contenant une relation faisait
/// tomber tout le contrôle — avec un message parlant de cast, qui ne dit rien des dépendances et
/// envoie chercher au mauvais endroit.</para>
///
/// <para>Le sens de la dégradation compte autant que la lecture : une forme inconnue doit rendre
/// <c>null</c>, que l'appelant traite comme « non attribué », et une dépendance non attribuée
/// reste <b>bloquante</b>. Ne pas savoir lire un propriétaire ne peut donc jamais desserrer la
/// garde.</para>
/// </summary>
public class MissingDependencyOwnerTests
{
    private static readonly Guid Solution = Guid.Parse("11111111-2222-3333-4444-555555555555");

    private static Entity Dependance(object? valeur)
    {
        var entity = new Entity("dependency");
        if (valeur is not null)
        {
            entity["requiredcomponentbasesolutionid"] = valeur;
        }

        return entity;
    }

    [Fact]
    public void An_entity_reference_yields_its_id()
    {
        var lu = ServiceClientDataverseGateway.OwningSolutionId(
            Dependance(new EntityReference("solution", Solution)));

        lu.Should().Be(Solution);
    }

    [Fact]
    public void A_bare_guid_yields_itself()
    {
        // La forme qui faisait tomber le contrôle en réel.
        var lu = ServiceClientDataverseGateway.OwningSolutionId(Dependance(Solution));

        lu.Should().Be(Solution, "la plateforme renvoie parfois l'identifiant brut, sans référence");
    }

    [Fact]
    public void A_missing_attribute_yields_null_rather_than_throwing()
    {
        ServiceClientDataverseGateway.OwningSolutionId(Dependance(null)).Should().BeNull();
    }

    [Fact]
    public void An_unexpected_shape_yields_null_rather_than_throwing()
    {
        // Une forme inconnue ne doit pas faire tomber le contrôle entier : elle rend « non
        // attribué », donc bloquant. C'est le sens sûr.
        ServiceClientDataverseGateway.OwningSolutionId(Dependance("pas un identifiant")).Should().BeNull();
    }
}
