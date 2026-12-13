using './main.bicep'

// Environnement de dev/démo D365ConsultantAgent (abonnement Visual Studio Enterprise — dev/test).
// Le mot de passe et l'object id de l'administrateur viennent de VARIABLES D'ENVIRONNEMENT :
// ils ne sont ni écrits ici, ni visibles dans l'historique du shell (invariant I9).
//   D365CONSULTANTAGENT_ADMIN_OID      = az ad signed-in-user show --query id -o tsv
//   D365CONSULTANTAGENT_PG_PASSWORD    = mot de passe fort, conservé par l'humain (il finit en Key Vault)

param namePrefix = 'd365agent'
param esnName = 'TEST-ESN'
param defaultTenant = 'e2e'
param adoOrgUrl = 'https://dev.azure.com/your-organization'
param adoProject = 'D365ConsultantAgentTest'
param adoRepo = 'customizations-demo'
param appServicePlanSku = 'B1'
param postgresAdminLogin = 'd365agent'
param entraClientId = readEnvironmentVariable('D365CONSULTANTAGENT_ENTRA_CLIENT_ID', '')
param mcpEntraClientId = readEnvironmentVariable('D365CONSULTANTAGENT_MCP_CLIENT_ID', '')
param dataverseUrl = readEnvironmentVariable('D365CONSULTANTAGENT_DV_URL', '')
param dataverseClientId = readEnvironmentVariable('D365CONSULTANTAGENT_DV_CLIENT_ID', '')
param dataverseTenantId = readEnvironmentVariable('D365CONSULTANTAGENT_DV_TENANT_ID', '')
param adminObjectId = readEnvironmentVariable('D365CONSULTANTAGENT_ADMIN_OID')
param postgresAdminPassword = readEnvironmentVariable('D365CONSULTANTAGENT_PG_PASSWORD')
