// F-605 (ADR-006 étape 4) — cellule d'isolation d'UNE ESN.
//
// Provisionne, pour une ESN, les trois ressources où porte le risque : son **coffre Key Vault**
// (secrets Dataverse/PAT de ses clients), son **conteneur Blob** (XML des solutions clientes) et
// sa **base** (schéma par client dedans). Le calcul (App Services) reste mutualisé — c'est là
// qu'est le coût. Réutilise le compte de stockage et le serveur PostgreSQL existants (mêmes que
// `main.bicep`) ; les identités managées MCP/AdminApi ont déjà le rôle « Storage Blob Data
// Contributor » au niveau du compte, donc le nouveau conteneur est couvert sans RBAC additionnel.
//
// Les trois OUTPUTS sont exactement les pointeurs à saisir sur l'ESN dans la console
// (POST /api/esn : keyVaultUri / blobContainer / databaseName) — c'est la boucle F-605.
//
// Déploiement (une ESN) :
//   az deployment group create -g <rg> -f infra/azure/esn-cell.bicep \
//     -p esnSlug=contoso storageAccountName=<st> postgresServerName=<pg> \
//        mcpPrincipalId=<...> adminApiPrincipalId=<...> adminObjectId=<...>
// (mcpPrincipalId / adminApiPrincipalId / storageAccountName sont des OUTPUTS de main.bicep.)

@description('Identifiant court de l\'ESN (minuscules, alphanumérique) — sert de préfixe aux ressources.')
@minLength(2)
@maxLength(9)
param esnSlug string

@description('Emplacement (par défaut celui du resource group).')
param location string = resourceGroup().location

@description('Préfixe de nommage, aligné sur main.bicep.')
param namePrefix string = 'd365agent'

@description('Compte de stockage EXISTANT (output storageAccountName de main.bicep).')
param storageAccountName string

@description('Serveur PostgreSQL flexible EXISTANT (nom, sans le FQDN).')
param postgresServerName string

@description('Principal de l\'identité managée du MCP (output mcpPrincipalId de main.bicep).')
param mcpPrincipalId string

@description('Principal de l\'identité managée de l\'AdminApi (output adminApiPrincipalId de main.bicep).')
param adminApiPrincipalId string

@description('Object id de l\'administrateur humain qui gère les secrets clients (Secrets Officer).')
param adminObjectId string

var slug = toLower(esnSlug)
var esnKeyVaultName = take('kv${uniqueString(resourceGroup().id, slug)}${slug}', 24)
var esnContainerName = '${slug}-artifacts'
var esnDatabaseName = '${namePrefix}_esn_${slug}'

// Rôles (mêmes GUID que main.bicep).
var keyVaultSecretsUser = subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '4633458b-17de-408a-b874-0445c86b69e6')
var keyVaultSecretsOfficer = subscriptionResourceId('Microsoft.Authorization/roleDefinitions', 'b86a8fe4-44ce-4948-aee5-eccb2c155cd7')

// --- Ressources existantes réutilisées -----------------------------------------------------
resource storage 'Microsoft.Storage/storageAccounts@2023-05-01' existing = {
  name: storageAccountName
}

resource blobService 'Microsoft.Storage/storageAccounts/blobServices@2023-05-01' existing = {
  parent: storage
  name: 'default'
}

resource postgres 'Microsoft.DBforPostgreSQL/flexibleServers@2024-08-01' existing = {
  name: postgresServerName
}

// --- Coffre de l'ESN (secrets Dataverse / PAT de ses clients, I9) --------------------------
resource esnKeyVault 'Microsoft.KeyVault/vaults@2024-11-01' = {
  name: esnKeyVaultName
  location: location
  properties: {
    sku: {
      family: 'A'
      name: 'standard'
    }
    tenantId: subscription().tenantId
    enableRbacAuthorization: true
    enableSoftDelete: true
    softDeleteRetentionInDays: 7
    publicNetworkAccess: 'Enabled'
  }
}

resource mcpAccess 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  scope: esnKeyVault
  name: guid(esnKeyVault.id, mcpPrincipalId, 'kv-secrets-user')
  properties: {
    roleDefinitionId: keyVaultSecretsUser
    principalId: mcpPrincipalId
    principalType: 'ServicePrincipal'
  }
}

resource adminApiAccess 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  scope: esnKeyVault
  name: guid(esnKeyVault.id, adminApiPrincipalId, 'kv-secrets-user')
  properties: {
    roleDefinitionId: keyVaultSecretsUser
    principalId: adminApiPrincipalId
    principalType: 'ServicePrincipal'
  }
}

// L'administrateur humain range les secrets clients de l'ESN dans SON coffre.
resource adminAccess 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  scope: esnKeyVault
  name: guid(esnKeyVault.id, adminObjectId, 'kv-secrets-officer')
  properties: {
    roleDefinitionId: keyVaultSecretsOfficer
    principalId: adminObjectId
    principalType: 'User'
  }
}

// --- Conteneur d'artefacts de l'ESN (XML des solutions clientes) ---------------------------
resource esnContainer 'Microsoft.Storage/storageAccounts/blobServices/containers@2023-05-01' = {
  parent: blobService
  name: esnContainerName
  properties: {
    publicAccess: 'None'
  }
}

// --- Base de l'ESN (un schéma par client dedans) -------------------------------------------
resource esnDatabase 'Microsoft.DBforPostgreSQL/flexibleServers/databases@2024-08-01' = {
  parent: postgres
  name: esnDatabaseName
  properties: {
    charset: 'UTF8'
    collation: 'en_US.utf8'
  }
}

// --- Les trois pointeurs à saisir sur l'ESN dans la console (ff_esn) ------------------------
output keyVaultUri string = esnKeyVault.properties.vaultUri
output blobContainer string = esnContainer.name
output databaseName string = esnDatabase.name
