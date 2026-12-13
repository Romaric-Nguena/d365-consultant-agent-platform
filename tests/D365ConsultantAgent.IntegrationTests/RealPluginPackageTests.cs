using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Dataverse;
using D365ConsultantAgent.Jobs;
using FluentAssertions;
using Microsoft.PowerPlatform.Dataverse.Client;
using Microsoft.Xrm.Sdk.Query;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>
/// Proposition #37, sur un **environnement réel** : un plugin qui a une dépendance se déploie via un
/// plugin package. C'est le seul point que les tests unitaires ne pouvaient pas prouver — ils
/// vérifient que l'archive respecte la spécification OPC/NuGet, pas que **Dataverse l'accepte**.
///
/// <para>La dépendance est un second assembly local plutôt qu'un paquet NuGet : le scénario est
/// identique (une DLL doit voyager avec le plugin) et le test ne dépend pas du réseau NuGet.</para>
///
/// <para>Le plugin n'est **pas signé** : c'est précisément un apport du plugin package par rapport à
/// l'enregistrement d'assembly, qui exigeait un nom fort (constaté le 19/07). Si Dataverse refusait,
/// ce test le dirait.</para>
/// </summary>
[Trait("Category", "RequiresDataverse")]
public class RealPluginPackageTests : IAsyncLifetime
{
    // Dataverse exige le préfixe de personnalisation de l'éditeur sur le nom unique d'un plugin
    // package — même règle que pour les colonnes (I8). « demo » est celui de l'éditeur d'env-test2.
    private const string PackageName = "demo_D365ConsultantAgentPackageProbe";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "d365agent-pkg-real", Guid.NewGuid().ToString("N"));
    private ServiceClientDataverseGateway _gateway = null!;
    private ServiceClient _client = null!;

    public Task InitializeAsync()
    {
        var options = DataverseTestConfiguration.Load();
        _gateway = new ServiceClientDataverseGateway(options);
        _client = new ServiceClient(
            $"AuthType=ClientSecret;Url={options.Url};ClientId={options.ClientId};ClientSecret={options.ClientSecret}");
        Directory.CreateDirectory(_root);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        // L'environnement du client ne doit rien garder de ce test.
        foreach (var (entity, idAttribute, attribute) in new[]
                 { ("pluginpackage", "pluginpackageid", "uniquename") })
        {
            var query = new QueryExpression(entity) { ColumnSet = new ColumnSet(idAttribute) };
            query.Criteria.AddCondition(attribute, ConditionOperator.Equal, PackageName);
            foreach (var found in _client.RetrieveMultiple(query).Entities)
            {
                await _client.DeleteAsync(entity, found.Id);
            }
        }

        _client.Dispose();
        _gateway.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task A_plugin_with_a_dependency_is_accepted_by_dataverse_as_a_package()
    {
        var assemblyPath = await BuildProbeAsync();

        // Le déployeur choisit la voie sur ce que le build a produit : la dépendance doit être vue.
        var dependencies = PluginPackageBuilder.FindDependencies(assemblyPath);
        dependencies.Select(Path.GetFileName).Should().Contain("Contoso.Shared.dll",
            "sans dépendance détectée, le test ne prouverait rien du chemin package");

        var package = PluginPackageBuilder.Build(PackageName, "1.0.0.0", assemblyPath, dependencies);

        var result = await _gateway.RegisterPluginPackageAsync(new DataversePluginPackageSpec(
            PackageName, package, "1.0.0.0", ["Contoso.Probe.EchoPlugin"]));

        result.PackageId.Should().NotBeEmpty("Dataverse a accepté et stocké le paquet");
        result.AssemblyId.Should().NotBeEmpty("Dataverse extrait le paquet et crée lui-même l'assembly");
        result.PluginTypeIds.Should().ContainKey("Contoso.Probe.EchoPlugin",
            "le type doit être découvert dans l'assembly empaqueté, sans qu'on l'écrive nous-mêmes");
    }

    /// <summary>Génère, puis compile réellement, un plugin net462 qui dépend d'un second assembly.</summary>
    private async Task<string> BuildProbeAsync()
    {
        var shared = Path.Combine(_root, "Contoso.Shared");
        var plugin = Path.Combine(_root, "Contoso.Probe");
        Directory.CreateDirectory(shared);
        Directory.CreateDirectory(plugin);

        await File.WriteAllTextAsync(Path.Combine(shared, "Contoso.Shared.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net462</TargetFramework>
                <AssemblyName>Contoso.Shared</AssemblyName>
              </PropertyGroup>
            </Project>
            """);
        await File.WriteAllTextAsync(Path.Combine(shared, "Greeter.cs"), """
            namespace Contoso.Shared
            {
                public static class Greeter
                {
                    public static string Greet(string name) => "hello " + name;
                }
            }
            """);

        await File.WriteAllTextAsync(Path.Combine(plugin, "Contoso.Probe.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net462</TargetFramework>
                <AssemblyName>Contoso.Probe</AssemblyName>
                <RootNamespace>Contoso.Probe</RootNamespace>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Microsoft.CrmSdk.CoreAssemblies" Version="9.0.2.51" />
                <ProjectReference Include="..\Contoso.Shared\Contoso.Shared.csproj" />
              </ItemGroup>
            </Project>
            """);
        await File.WriteAllTextAsync(Path.Combine(plugin, "EchoPlugin.cs"), """
            using System;
            using Microsoft.Xrm.Sdk;

            namespace Contoso.Probe
            {
                public class EchoPlugin : IPlugin
                {
                    public void Execute(IServiceProvider serviceProvider)
                    {
                        // L'appel à la dépendance est ce qui rend l'assembly RÉELLEMENT dépendant :
                        // sans usage, le compilateur ne copierait pas la DLL à côté du binaire.
                        var tracing = (ITracingService)serviceProvider.GetService(typeof(ITracingService));
                        tracing?.Trace(Contoso.Shared.Greeter.Greet("dataverse"));
                    }
                }
            }
            """);

        var project = Path.Combine(plugin, "Contoso.Probe.csproj");
        using var build = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("dotnet")
        {
            Arguments = $"build \"{project}\" -c Release --nologo",
            WorkingDirectory = _root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        var output = await build.StandardOutput.ReadToEndAsync() + await build.StandardError.ReadToEndAsync();
        await build.WaitForExitAsync();
        build.ExitCode.Should().Be(0, $"la sonde doit compiler. Sortie :{Environment.NewLine}{output}");

        // `obj` contient aussi une copie intermédiaire : seule celle de `bin` a les dépendances à côté.
        var separator = Path.DirectorySeparatorChar;
        return Directory.EnumerateFiles(plugin, "Contoso.Probe.dll", SearchOption.AllDirectories)
            .Single(f => f.Contains($"{separator}bin{separator}Release{separator}"));
    }
}
