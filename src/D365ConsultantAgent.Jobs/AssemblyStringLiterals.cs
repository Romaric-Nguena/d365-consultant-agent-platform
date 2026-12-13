using System.Collections.Immutable;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace D365ConsultantAgent.Jobs;

/// <summary>
/// Les chaînes littérales d'une assembly .NET, lues sans la charger (#84).
///
/// <para><b>Pourquoi la lire plutôt que le source.</b> C'est l'assembly qu'on déploie, pas le
/// dépôt : elle porte donc exactement ce que l'environnement exécutera, y compris ce qui vient d'un
/// fichier oublié ou d'une classe héritée d'un autre ticket. Le source, lui, peut avoir changé
/// depuis la compilation.</para>
///
/// <para><b>Comment.</b> Le tas <c>#US</c> d'un fichier PE contient toutes les chaînes du code IL,
/// et <see cref="MetadataReader"/> sait le parcourir sans exécuter la moindre ligne — donc sans
/// charger l'assembly dans le processus, ce qui serait à la fois inutile et dangereux pour du code
/// venu d'un client.</para>
/// </summary>
public static class AssemblyStringLiterals
{
    /// <summary>
    /// Toutes les chaînes du tas utilisateur, ou une liste vide si le contenu n'est pas une
    /// assembly lisible — un paquet NuGet, un fichier tronqué. L'absence de lecture ne doit jamais
    /// faire échouer un déploiement : ce contrôle est un avertissement, pas une barrière.
    /// </summary>
    public static IReadOnlyList<string> Read(byte[] content)
    {
        if (content is null || content.Length == 0)
        {
            return [];
        }

        try
        {
            using var flux = new MemoryStream(content, writable: false);
            using var pe = new PEReader(flux);
            if (!pe.HasMetadata)
            {
                return [];
            }

            var metadata = pe.GetMetadataReader();
            var chaines = ImmutableArray.CreateBuilder<string>();

            // Le tas #US se parcourt par sauts : chaque handle donne le suivant, jusqu'au handle
            // nul. Il n'existe pas d'énumération de plus haut niveau.
            var handle = MetadataTokens.UserStringHandle(0);
            while (true)
            {
                handle = metadata.GetNextHandle(handle);
                if (handle.IsNil)
                {
                    break;
                }

                chaines.Add(metadata.GetUserString(handle));
            }

            return chaines.ToImmutable();
        }
        catch (Exception ex) when (ex is BadImageFormatException or InvalidOperationException or IOException)
        {
            return [];
        }
    }
}
