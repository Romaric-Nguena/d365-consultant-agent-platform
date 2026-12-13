using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Jobs;
using FluentAssertions;

namespace D365ConsultantAgent.UnitTests;

/// <summary>
/// Proposition #37 : seuls les plugins **sans aucune dépendance** étaient déployables. Le code
/// documentait que « les dépendances passent par des plugin packages » (ILMerge n'étant pas supporté
/// par Microsoft), mais rien ne les implémentait — un plugin référençant la moindre bibliothèque
/// échouait, cas courant en TMA.
/// </summary>
public class PluginPackageBuilderTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "d365agent-pkg", Guid.NewGuid().ToString("N"));

    public PluginPackageBuilderTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string File_(string name, string content = "x")
    {
        var path = Path.Combine(_dir, name);
        System.IO.File.WriteAllText(path, content);
        return path;
    }

    private static IReadOnlyList<string> Entries(byte[] nupkg)
    {
        using var archive = new ZipArchive(new MemoryStream(nupkg), ZipArchiveMode.Read);
        return archive.Entries.Select(e => e.FullName).ToList();
    }

    private static string Read(byte[] nupkg, string entry)
    {
        using var archive = new ZipArchive(new MemoryStream(nupkg), ZipArchiveMode.Read);
        using var reader = new StreamReader(archive.GetEntry(entry)!.Open(), Encoding.UTF8);
        return reader.ReadToEnd();
    }

    [Fact]
    public void The_package_carries_the_plugin_and_its_dependencies()
    {
        var plugin = File_("Contoso.Plugins.dll");
        var dependency = File_("Contoso.Shared.dll");

        var nupkg = PluginPackageBuilder.Build("Contoso.Plugins", "1.2.3.0", plugin, [dependency]);

        Entries(nupkg).Should().Contain([
            "Contoso.Plugins.nuspec",
            "[Content_Types].xml",
            "lib/net462/Contoso.Plugins.dll",
            "lib/net462/Contoso.Shared.dll",
        ]);
    }

    [Fact]
    public void The_manifest_declares_the_identity_dataverse_will_read()
    {
        var nupkg = PluginPackageBuilder.Build("Contoso.Plugins", "2.0.0.0", File_("Contoso.Plugins.dll"), []);

        var metadata = XDocument.Parse(Read(nupkg, "Contoso.Plugins.nuspec")).Root!.Elements().First();
        metadata.Elements().Single(e => e.Name.LocalName == "id").Value.Should().Be("Contoso.Plugins");
        metadata.Elements().Single(e => e.Name.LocalName == "version").Value.Should().Be("2.0.0.0");
    }

    [Fact]
    public void The_opc_content_types_entry_is_present()
    {
        // Sans elle, les bibliothèques NuGet qui ouvrent le paquet côté Dataverse le rejettent comme
        // corrompu — un .nupkg est une archive OPC, pas un simple zip.
        var nupkg = PluginPackageBuilder.Build("Contoso.Plugins", "1.0.0.0", File_("Contoso.Plugins.dll"), []);

        Read(nupkg, "[Content_Types].xml").Should().Contain("Extension=\"dll\"");
    }

    [Fact]
    public void Assemblies_provided_by_the_platform_are_never_embedded()
    {
        // Les embarquer ferait entrer la version du paquet en conflit avec celle de l'hôte.
        File_("Contoso.Plugins.dll");
        File_("Microsoft.Xrm.Sdk.dll");
        File_("Microsoft.Crm.Sdk.Proxy.dll");
        File_("Newtonsoft.Json.dll");
        var vraie = File_("Contoso.Shared.dll");

        PluginPackageBuilder.FindDependencies(Path.Combine(_dir, "Contoso.Plugins.dll"))
            .Should().BeEquivalentTo([vraie]);
    }

    [Fact]
    public void A_plugin_without_dependencies_reports_none()
    {
        // C'est ce résultat qui fait choisir la voie assembly, éprouvée, plutôt que le paquet.
        File_("Contoso.Plugins.dll");
        File_("Microsoft.Xrm.Sdk.dll");

        PluginPackageBuilder.FindDependencies(Path.Combine(_dir, "Contoso.Plugins.dll")).Should().BeEmpty();
    }

    [Fact]
    public void A_missing_assembly_is_refused_with_a_readable_message()
    {
        var act = () => PluginPackageBuilder.Build("Contoso.Plugins", "1.0.0.0", Path.Combine(_dir, "absent.dll"), []);

        act.Should().Throw<PluginPipelineException>().WithMessage("*was not found*");
    }
}
