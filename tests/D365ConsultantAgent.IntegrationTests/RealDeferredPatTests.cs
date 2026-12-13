using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Jobs;
using FluentAssertions;
using Microsoft.Extensions.Configuration;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>
/// Proposition #33, incrément 2, contre le **vrai** Azure DevOps : le PAT n'est plus résolu à la
/// lecture de la connexion mais **au moment de l'appel**, de façon asynchrone. Les tests unitaires
/// prouvent que le pointeur voyage ; celui-ci prouve que la valeur arrive bien jusqu'à l'en-tête
/// HTTP et qu'Azure DevOps l'accepte.
///
/// <para>Volontairement **en lecture seule** : écrire ici toucherait un ticket réellement livré.</para>
/// </summary>
[Trait("Category", "RequiresAdo")]
public class RealDeferredPatTests
{
    [Fact]
    public async Task A_deferred_pat_reaches_azure_devops()
    {
        var configuration = new ConfigurationBuilder().AddEnvironmentVariables().Build();
        var section = configuration.GetSection(AdoOptions.SectionName);
        var workItemId = section["TestWorkItemId"];
        var pat = section["Pat"];

        workItemId.Should().NotBeNullOrWhiteSpace("set Ado:TestWorkItemId (an existing work item id)");
        pat.Should().NotBeNullOrWhiteSpace("set Ado:Pat before running RequiresAdo tests");

        var resolutions = 0;
        var ado = new AdoOptions
        {
            OrgUrl = section["OrgUrl"],
            Project = section["Project"],
            Repo = section["Repo"],
            // Pas de `Pat` : uniquement le fournisseur différé, comme le fait désormais
            // TenantConnectionsReader pour la connexion d'un client.
            PatProvider = _ =>
            {
                resolutions++;
                return Task.FromResult<string?>(pat);
            },
        };

        ado.IsConfigured.Should().BeTrue("un PAT différé compte comme configuré");
        resolutions.Should().Be(0, "rien ne doit être résolu avant l'appel");

        var tracker = new GitWorkTracker(new CodeIndexOptions(), ado);
        var workItem = await tracker.GetWorkItemAsync(workItemId!);

        workItem.Should().NotBeNull("Azure DevOps a accepté le jeton résolu à l'appel");
        workItem!.Id.Should().Be(workItemId);
        resolutions.Should().BeGreaterThan(0, "la résolution a bien eu lieu au point d'usage");
    }
}
