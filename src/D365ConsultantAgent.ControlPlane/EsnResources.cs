using Npgsql;

namespace D365ConsultantAgent.ControlPlane;

/// <summary>
/// Résout les **ressources effectives** d'une ESN (F-605, ADR-006 étape 4) : sa base, son conteneur
/// d'artefacts, son coffre de secrets. Règle unique et pure : le pointeur de l'ESN, s'il est
/// renseigné, prime ; sinon on retombe sur la ressource **d'instance** mutualisée. Le mono-instance
/// actuel (aucun pointeur d'ESN) reste donc strictement inchangé — rétro-compatibilité par
/// construction, prouvée par les tests. Aucune ressource externe touchée ici : c'est du calcul de nom.
/// </summary>
public static class EsnResources
{
    /// <summary>
    /// Chaîne de connexion du plan de contrôle pour l'ESN : sa base si elle en a une dédiée, sinon
    /// celle d'instance. On ne remplace que le nom de base — hôte, identifiants et options d'instance
    /// sont conservés (ADR-006 : « le nom de la base devient une fonction de l'ESN »).
    /// </summary>
    public static string ControlPlaneConnection(string instanceConnectionString, string? esnDatabaseName)
    {
        if (string.IsNullOrWhiteSpace(esnDatabaseName))
        {
            return instanceConnectionString;
        }

        return new NpgsqlConnectionStringBuilder(instanceConnectionString) { Database = esnDatabaseName }.ConnectionString;
    }

    /// <summary>Conteneur d'artefacts de l'ESN, ou celui d'instance à défaut.</summary>
    public static string ArtifactContainer(string instanceContainer, string? esnBlobContainer) =>
        string.IsNullOrWhiteSpace(esnBlobContainer) ? instanceContainer : esnBlobContainer;

    /// <summary>Coffre de secrets de l'ESN, ou celui d'instance à défaut (peut être nul si aucun n'est câblé).</summary>
    public static string? KeyVaultUri(string? instanceVaultUri, string? esnKeyVaultUri) =>
        string.IsNullOrWhiteSpace(esnKeyVaultUri) ? instanceVaultUri : esnKeyVaultUri;
}
