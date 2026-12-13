using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Dataverse;
using FluentAssertions;
using Microsoft.Extensions.Configuration;

namespace D365ConsultantAgent.UnitTests;

/// <summary>F-401: ConnectionsJson holds pointers; secrets resolve at use time via ISecretResolver (I9).</summary>
public class TenantConnectionsReaderTests
{
    private static ISecretResolver Secrets(params (string Key, string Value)[] entries) =>
        new ConfigurationSecretResolver(
            new ConfigurationBuilder().AddInMemoryCollection(entries.ToDictionary(e => e.Key, e => (string?)e.Value)).Build());

    [Fact]
    public async Task Dataverse_connection_defers_the_secret_pointer_to_use_time()
    {
        const string json = """
            {"dataverse":{"url":"https://org.crm4.dynamics.com","authMode":"UsernamePassword",
             "username":"svc@acme.example","secretRef":"Tenants:acme:Dataverse"}}
            """;

        var options = TenantConnectionsReader.ReadDataverse(json, Secrets(("Tenants:acme:Dataverse", "s3cret")));

        options.Should().NotBeNull();
        options!.Url.Should().Be("https://org.crm4.dynamics.com");
        options.AuthMode.Should().Be(DataverseAuthMode.UsernamePassword);
        options.Username.Should().Be("svc@acme.example");

        // Proposition #33 : le pointeur voyage, la valeur non. Rien n'est résolu ici — ce code est
        // appelé depuis des fabriques d'injection **synchrones**, où résoudre bloquerait un thread
        // du pool sur un appel réseau au coffre.
        options.Password.Should().BeNull("la valeur ne doit pas être résolue à la lecture");
        options.ClientSecret.Should().BeNull();
        options.SecretProvider.Should().NotBeNull("la résolution est différée au point d'usage");
        (await options.SecretProvider!(default)).Should().Be("s3cret");
    }

    [Fact]
    public async Task Client_secret_mode_keeps_the_pointer_until_the_connection_opens()
    {
        const string json = """
            {"dataverse":{"url":"https://org.crm4.dynamics.com","authMode":"ClientSecret",
             "clientId":"app-id","tenantId":"tid","secretRef":"Tenants:acme:Dataverse"}}
            """;

        var options = TenantConnectionsReader.ReadDataverse(json, Secrets(("Tenants:acme:Dataverse", "app-secret")));

        options!.ClientSecret.Should().BeNull("la valeur ne circule pas dans les couches hautes (I9)");
        options.Password.Should().BeNull();
        options.TenantId.Should().Be("tid");
        (await options.SecretProvider!(default)).Should().Be("app-secret");
    }

    [Fact]
    public void Ado_connection_requires_every_field_and_a_pat_pointer()
    {
        const string json = """
            {"ado":{"orgUrl":"https://dev.azure.com/acme","project":"TMA","repo":"custos","patSecretRef":"Tenants:acme:AdoPat"}}
            """;

        TenantConnectionsReader.ReadAdo(json, Secrets(("Tenants:acme:AdoPat", "pat"))).Should().NotBeNull();
        // Le POINTEUR est exigé ; sa valeur ne l'est plus à ce stade — elle est résolue à l'appel.
        TenantConnectionsReader.ReadAdo(json, Secrets()).Should().NotBeNull(
            "un secret momentanément irrésoluble ne doit pas faire disparaître la connexion du client");
        const string sansPointeur = """
            {"ado":{"orgUrl":"https://dev.azure.com/acme","project":"TMA","repo":"custos"}}
            """;
        TenantConnectionsReader.ReadAdo(sansPointeur, Secrets()).Should().BeNull("aucun pointeur déclaré");
        TenantConnectionsReader.ReadAdo(null, Secrets()).Should().BeNull();
        TenantConnectionsReader.ReadAdo("not-json", Secrets()).Should().BeNull();
    }
}
