using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using D365ConsultantAgent.Core.Abstractions;

namespace D365ConsultantAgent.Jobs;

/// <summary>
/// Construit un **plugin package** Dataverse (F-707 / proposition #37) : un paquet NuGet portant
/// l'assembly du plugin **et ses dépendances**.
///
/// <para>Sans lui, seuls les plugins **sans aucune dépendance** étaient déployables : le code
/// documentait que « les dépendances passent par des plugin packages » (ILMerge n'étant pas
/// supporté par Microsoft), mais rien ne les implémentait. Un plugin référençant la moindre
/// bibliothèque échouait — cas courant en TMA, pas cas limite.</para>
///
/// <para><b>Pourquoi construire le paquet ici plutôt que par <c>dotnet pack</c></b> : la voie
/// Microsoft suppose d'ajouter <c>Microsoft.PowerApps.MSBuild.Plugin</c> au projet. Or D365ConsultantAgent
/// travaille sur les dépôts **existants** des clients : exiger une modification de chaque
/// <c>csproj</c> avant tout déploiement serait un obstacle à la reprise de l'existant, qui est
/// précisément l'usage visé. Un <c>.nupkg</c> est une archive zip — on la produit avec la BCL,
/// sans aucune dépendance nouvelle.</para>
/// </summary>
public static class PluginPackageBuilder
{
    /// <summary>Cible du plugin : Dataverse exécute les plugins en .NET Framework 4.6.2.</summary>
    private const string TargetFramework = "net462";

    /// <summary>
    /// Assemblies fournies par la plateforme : les embarquer ferait entrer en conflit la version du
    /// paquet avec celle de l'hôte, ce que Dataverse refuse.
    /// </summary>
    private static readonly HashSet<string> ProvidedByDataverse = new(StringComparer.OrdinalIgnoreCase)
    {
        "Microsoft.Xrm.Sdk.dll",
        "Microsoft.Crm.Sdk.Proxy.dll",
        "Microsoft.Xrm.Sdk.Deployment.dll",
        "Microsoft.IdentityModel.Clients.ActiveDirectory.dll",
        "Newtonsoft.Json.dll",
    };

    /// <summary>
    /// Dépendances **réelles** d'un plugin : les DLL produites à côté de l'assembly, hors assembly
    /// lui-même et hors bibliothèques déjà fournies par Dataverse. C'est cette liste, et non une
    /// déclaration dans le <c>csproj</c>, qui décide s'il faut un paquet : ce qui compte est ce qui
    /// devrait voyager, pas ce qui est déclaré.
    /// </summary>
    public static IReadOnlyList<string> FindDependencies(string assemblyPath)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(assemblyPath));
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            return [];
        }

        var assemblyName = Path.GetFileName(assemblyPath);
        return Directory.EnumerateFiles(directory, "*.dll", SearchOption.TopDirectoryOnly)
            .Where(f => !string.Equals(Path.GetFileName(f), assemblyName, StringComparison.OrdinalIgnoreCase))
            .Where(f => !ProvidedByDataverse.Contains(Path.GetFileName(f)))
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Assemble le <c>.nupkg</c>. <paramref name="packageId"/> devient le nom unique du paquet dans
    /// Dataverse ; <paramref name="version"/> doit être une version NuGet valide.
    /// </summary>
    public static byte[] Build(string packageId, string version, string assemblyPath, IReadOnlyList<string> dependencies)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packageId);
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        if (!File.Exists(assemblyPath))
        {
            throw new PluginPipelineException($"Assembly '{assemblyPath}' was not found: nothing to package.");
        }

        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            Write(archive, $"{packageId}.nuspec", Encoding.UTF8.GetBytes(Nuspec(packageId, version)));

            // Un .nupkg est une archive OPC : sans [Content_Types].xml, les bibliothèques NuGet qui
            // l'ouvrent côté Dataverse le rejettent comme corrompu.
            Write(archive, "[Content_Types].xml", Encoding.UTF8.GetBytes(ContentTypes()));

            foreach (var file in new[] { assemblyPath }.Concat(dependencies))
            {
                Write(archive, $"lib/{TargetFramework}/{Path.GetFileName(file)}", File.ReadAllBytes(file));
            }
        }

        return buffer.ToArray();
    }

    private static void Write(ZipArchive archive, string entryName, byte[] content)
    {
        var entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
        using var stream = entry.Open();
        stream.Write(content, 0, content.Length);
    }

    private static string Nuspec(string packageId, string version)
    {
        XNamespace ns = "http://schemas.microsoft.com/packaging/2012/06/nuspec.xsd";
        return new XDocument(
            new XDeclaration("1.0", "utf-8", null),
            new XElement(ns + "package",
                new XElement(ns + "metadata",
                    new XElement(ns + "id", packageId),
                    new XElement(ns + "version", version),
                    new XElement(ns + "authors", "D365ConsultantAgent"),
                    new XElement(ns + "description", $"Plug-in package {packageId} built by D365ConsultantAgent."))))
            .ToString();
    }

    private static string ContentTypes()
    {
        XNamespace ns = "http://schemas.openxmlformats.org/package/2006/content-types";
        return new XDocument(
            new XDeclaration("1.0", "utf-8", null),
            new XElement(ns + "Types",
                new XElement(ns + "Default", new XAttribute("Extension", "dll"),
                    new XAttribute("ContentType", "application/octet-stream")),
                new XElement(ns + "Default", new XAttribute("Extension", "nuspec"),
                    new XAttribute("ContentType", "application/octet-stream")),
                new XElement(ns + "Default", new XAttribute("Extension", "xml"),
                    new XAttribute("ContentType", "application/xml"))))
            .ToString();
    }
}
