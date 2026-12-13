using D365ConsultantAgent.Core.Domain;
using FluentAssertions;

namespace D365ConsultantAgent.UnitTests;

/// <summary>
/// L8/#105, etape (a) d'ADR-020. C'est ICI que l'invariant I1 se joue : le modele ne produit jamais
/// de JSON, il designe une etape et un parametre et fournit une valeur simple. La frontiere est
/// VERIFIABLE — le type du noeud existant la tranche.
/// </summary>
public class FlowClientDataTests
{
    /// <summary>Un clientdata reel, dans la forme donnee par la documentation officielle.</summary>
    private const string ClientData = """
    {
      "properties": {
        "connectionReferences": {
          "shared_commondataserviceforapps": { "api": { "name": "shared_commondataserviceforapps" } },
          "shared_office365": { "api": { "name": "shared_office365" } }
        },
        "definition": {
          "$schema": "https://schema.management.azure.com/providers/Microsoft.Logic/schemas/2016-06-01/workflowdefinition.json#",
          "contentVersion": "1.0.0.0",
          "triggers": {
            "manual": { "type": "Request", "kind": "Button", "inputs": { "schema": { "type": "object" } } }
          },
          "actions": {
            "List_rows": {
              "runAfter": {},
              "type": "OpenApiConnection",
              "inputs": {
                "host": {
                  "apiId": "/providers/Microsoft.PowerApps/apis/shared_commondataserviceforapps",
                  "connectionName": "shared_commondataserviceforapps",
                  "operationId": "ListRecords"
                },
                "parameters": { "entityName": "accounts", "$select": "name", "$top": 1 }
              }
            },
            "Envoyer_un_email": {
              "runAfter": { "List_rows": ["Succeeded"] },
              "type": "OpenApiConnection",
              "inputs": {
                "host": { "apiId": "/providers/Microsoft.PowerApps/apis/shared_office365", "operationId": "SendEmailV2" },
                "parameters": {
                  "emailMessage/Subject": "Rapport quotidien",
                  "emailMessage/To": "equipe@contoso.example",
                  "emailMessage/Attachments": [ { "Name": "a.pdf" } ]
                }
              }
            }
          }
        }
      },
      "schemaVersion": "1.0.0.0"
    }
    """;

    [Fact]
    public void La_lecture_rend_le_declencheur_les_etapes_et_leurs_CONNECTEURS()
    {
        var lu = FlowClientData.Read(ClientData);

        lu.Triggers.Should().ContainSingle().Which.Kind.Should().Be("Button");
        lu.Actions.Select(a => a.Name).Should().Equal("List_rows", "Envoyer_un_email");

        var email = lu.Actions.Single(a => a.Name == "Envoyer_un_email");
        email.Connector.Should().Be("shared_office365", "c'est ce qui repond a « ce flux envoie-t-il des mails ? »");
        email.OperationId.Should().Be("SendEmailV2");
        email.RunAfter.Should().ContainSingle().Which.Should().Be("List_rows");

        lu.ConnectionReferences.Should().Equal("shared_commondataserviceforapps", "shared_office365");
    }

    [Fact]
    public void Seuls_les_parametres_SCALAIRES_sont_rendus()
    {
        // Ils sont exactement ceux que le patch accepte. Rendre les autres laisserait croire qu'ils
        // sont modifiables, et le refus n'arriverait qu'apres coup.
        var email = FlowClientData.Read(ClientData).Actions.Single(a => a.Name == "Envoyer_un_email");

        email.Parameters.Keys.Should().Contain(["emailMessage/Subject", "emailMessage/To"]);
        email.Parameters.Keys.Should().NotContain("emailMessage/Attachments", "c'est un tableau");
    }

    [Fact]
    public void Le_patch_remplace_la_valeur_et_rend_la_PRECEDENTE()
    {
        // L'ancienne valeur est ce qui rend le patch reversible ; un journal qui ne dit que
        // « modifie » ne permet pas de revenir en arriere.
        var (nouveau, ancienne) = FlowClientData.PatchParameter(
            ClientData, "Envoyer_un_email", "emailMessage/To", "direction@contoso.example");

        ancienne.Should().Be("equipe@contoso.example");

        var relu = FlowClientData.Read(nouveau).Actions.Single(a => a.Name == "Envoyer_un_email");
        relu.Parameters["emailMessage/To"].Should().Be("direction@contoso.example");
        relu.Parameters["emailMessage/Subject"].Should().Be("Rapport quotidien", "le reste est intact");
    }

    [Fact]
    public void Le_patch_d_un_parametre_STRUCTURE_est_refuse_c_est_la_frontiere_de_I1()
    {
        // Remplacer un objet ou un tableau, ce n'est plus changer une valeur : c'est reecrire une
        // partie du programme. La frontiere est posee sur le TYPE du noeud existant, pas sur une
        // appreciation.
        var act = () => FlowClientData.PatchParameter(
            ClientData, "Envoyer_un_email", "emailMessage/Attachments", "[]");

        act.Should().Throw<FlowDefinitionException>()
            .WithMessage("*structured value*").WithMessage("*I1*");
    }

    [Fact]
    public void Une_etape_INCONNUE_est_refusee_en_NOMMANT_les_etapes_disponibles()
    {
        var act = () => FlowClientData.PatchParameter(ClientData, "Envoyer_un_SMS", "x", "y");

        act.Should().Throw<FlowDefinitionException>()
            .WithMessage("*Envoyer_un_SMS*").WithMessage("*List_rows*").WithMessage("*read_flow*");
    }

    [Fact]
    public void Un_parametre_ABSENT_ne_s_AJOUTE_pas_par_un_patch()
    {
        // Ajouter un parametre, ce serait changer ce que l'etape APPELLE, pas la valeur qu'elle
        // passe — donc de l'authoring.
        var act = () => FlowClientData.PatchParameter(ClientData, "List_rows", "$filter", "statecode eq 0");

        act.Should().Throw<FlowDefinitionException>()
            .WithMessage("*has no*parameter*").WithMessage("*entityName*");
    }

    [Fact]
    public void Un_declencheur_se_patche_comme_une_etape()
    {
        const string minute = """
        {"properties":{"definition":{"triggers":{"Recurrence":{"type":"Recurrence","inputs":{"parameters":{"frequency":"Day","interval":1}}}},"actions":{}}}}
        """;

        var (nouveau, ancienne) = FlowClientData.PatchParameter(minute, "Recurrence", "interval", "7");

        ancienne.Should().Be("1");
        FlowClientData.Read(nouveau).Triggers.Single().Parameters["interval"].Should().Be("7");
    }

    [Fact]
    public void Un_clientdata_VIDE_est_refuse_en_disant_pourquoi()
    {
        var act = () => FlowClientData.Read(null);

        act.Should().Throw<FlowDefinitionException>().WithMessage("*modern cloud flows*");
    }

    [Fact]
    public void Un_clientdata_SANS_definition_est_refuse_sans_laisser_croire_a_un_flux_vide()
    {
        var act = () => FlowClientData.Read("""{"properties":{}}""");

        act.Should().Throw<FlowDefinitionException>().WithMessage("*properties.definition*");
    }
}
