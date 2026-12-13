// D365ConsultantAgent — infrastructure Azure (F-601), déploiement au niveau resource group.
//   az deployment group create -g <rg> -f infra/azure/main.bicep -p @infra/azure/main.dev.bicepparam
// Rejouable : toutes les ressources sont idempotentes (mêmes noms → mise à jour en place).
// Aucun secret n'est écrit ici : les mots de passe/secrets sont passés en paramètres sécurisés
// et atterrissent dans Key Vault, jamais dans la configuration des applications (invariant I9).

@description('Préfixe de nommage des ressources (3-11 caractères, minuscules).')
@minLength(3)
@maxLength(11)
param namePrefix string = 'd365agent'

@description('Région de déploiement.')
param location string = resourceGroup().location

@description('Administrateur PostgreSQL.')
param postgresAdminLogin string = 'd365agent'

@description('Mot de passe PostgreSQL — passé au déploiement, stocké en Key Vault, jamais commité.')
@secure()
param postgresAdminPassword string

@description('Object id de l\'administrateur humain (az ad signed-in-user show --query id) : accès Key Vault.')
param adminObjectId string

@description('SKU du plan App Service. B1 = le plus petit avec Always On (requis par un serveur MCP).')
param appServicePlanSku string = 'B1'

@description('''
Client id de l'app registration Entra qui protège la console d'administration et son API
(F-601, dette #4). Vide = authentification désactivée (dev local uniquement).
''')
param entraClientId string = ''

@description('Nom de la société de services qui exploite cette instance (une instance = une ESN, cf. ADR-006).')
param esnName string = ''

@description('''
Client id de l'app registration Entra qui protège le SERVEUR MCP (I7, F-602). Le serveur devient
un resource server OAuth 2.1 : jetons validés, en-tête X-D365ConsultantAgent-Tenant plus jamais suffisant.
Vide = mode DevAuth, qui n'authentifie personne — réservé au développement local.
''')
param mcpEntraClientId string = ''

@description('Client par défaut du serveur MCP, pour les clients MCP sans en-tête HTTP personnalisé (Claude, ChatGPT).')
param defaultTenant string = ''

@description('Restitution Azure DevOps (F-606). Vide = restitution désactivée sur cette instance. Le PAT vient de Key Vault, jamais des paramètres.')
param adoOrgUrl string = ''
param adoProject string = ''
param adoRepo string = ''
// Aucun defaut, et c'est deliberé (ADR-018, #54) : « Resolved » est un etat du process AGILE,
// absent de Basic — le process par defaut d'Azure DevOps — et de Scrum. Le livrer comme defaut
// d'instance faisait echouer le changement d'etat chez tout client en Basic (alerte #48). Un etat
// faux casse la livraison ; pas d'etat ne casse rien. Chaque client renseigne le sien dans la console.
param adoDeliveryState string = ''

@description('''
Connexion Dataverse du serveur MCP (mode app registration). Le SECRET n'est pas un paramètre :
il doit préexister en Key Vault sous le nom « Dataverse--ClientSecret » et n'est référencé que
par URI (I9). Url vide = aucune connexion Dataverse configurée sur l'instance.
NOTE : l'app registration doit vivre dans le tenant de l'ENVIRONNEMENT Dataverse, qui n'est pas
forcément celui de l'abonnement Azure.
''')
param dataverseUrl string = ''
param dataverseClientId string = ''
param dataverseTenantId string = ''

@description('Suffixe unique dérivé du resource group : évite les collisions de noms globaux.')
var unique = uniqueString(resourceGroup().id)
var postgresName = '${namePrefix}-pg-${unique}'
var keyVaultName = take('${namePrefix}kv${unique}', 24)
var storageName = take('${namePrefix}st${unique}', 24)
var mcpAppName = '${namePrefix}-mcp-${unique}'
var adminApiName = '${namePrefix}-api-${unique}'
var databaseName = 'd365agent'

// --- Base de contrôle : PostgreSQL Flexible Server (Burstable, le moins cher) --------------
resource postgres 'Microsoft.DBforPostgreSQL/flexibleServers@2024-08-01' = {
  name: postgresName
  location: location
  sku: {
    name: 'Standard_B1ms'
    tier: 'Burstable'
  }
  properties: {
    version: '16'
    administratorLogin: postgresAdminLogin
    administratorLoginPassword: postgresAdminPassword
    storage: {
      storageSizeGB: 32
    }
    backup: {
      backupRetentionDays: 7
      geoRedundantBackup: 'Disabled'
    }
    highAvailability: {
      mode: 'Disabled'
    }
    network: {
      publicNetworkAccess: 'Enabled'
    }
  }
}

resource database 'Microsoft.DBforPostgreSQL/flexibleServers/databases@2024-08-01' = {
  parent: postgres
  name: databaseName
  properties: {
    charset: 'UTF8'
    collation: 'en_US.utf8'
  }
}

// Les App Services sortent par des IP Azure : cette règle « services Azure » suffit tant que
// l'on reste sans VNet (le durcissement réseau viendra avec la production, L9).
resource postgresFirewallAzure 'Microsoft.DBforPostgreSQL/flexibleServers/firewallRules@2024-08-01' = {
  parent: postgres
  name: 'AllowAzureServices'
  properties: {
    startIpAddress: '0.0.0.0'
    endIpAddress: '0.0.0.0'
  }
}

// --- Secrets : Key Vault (RBAC, pas de politiques d'accès héritées) ------------------------
resource keyVault 'Microsoft.KeyVault/vaults@2024-11-01' = {
  name: keyVaultName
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

// La chaîne de connexion complète vit en Key Vault : les applications ne reçoivent qu'une
// référence Key Vault, jamais la valeur (I9).
resource controlPlaneSecret 'Microsoft.KeyVault/vaults/secrets@2024-11-01' = {
  parent: keyVault
  name: 'ConnectionStrings--ControlPlane'
  properties: {
    value: 'Host=${postgres.properties.fullyQualifiedDomainName};Port=5432;Database=${databaseName};Username=${postgresAdminLogin};Password=${postgresAdminPassword};SSL Mode=Require;Trust Server Certificate=true'
  }
}

// --- Artefacts : Storage Blob --------------------------------------------------------------
resource storage 'Microsoft.Storage/storageAccounts@2023-05-01' = {
  name: storageName
  location: location
  sku: {
    name: 'Standard_LRS'
  }
  kind: 'StorageV2'
  properties: {
    minimumTlsVersion: 'TLS1_2'
    allowBlobPublicAccess: false
    supportsHttpsTrafficOnly: true
  }
}

resource blobService 'Microsoft.Storage/storageAccounts/blobServices@2023-05-01' = {
  parent: storage
  name: 'default'
}

resource artifactsContainer 'Microsoft.Storage/storageAccounts/blobServices/containers@2023-05-01' = {
  parent: blobService
  name: 'artifacts'
  properties: {
    publicAccess: 'None'
  }
}

// --- Observabilité : Log Analytics + Application Insights (proposition #3) -----------------
resource logAnalytics 'Microsoft.OperationalInsights/workspaces@2023-09-01' = {
  name: '${namePrefix}-logs-${unique}'
  location: location
  properties: {
    sku: {
      name: 'PerGB2018'
    }
    retentionInDays: 30
  }
}

resource insights 'Microsoft.Insights/components@2020-02-02' = {
  name: '${namePrefix}-ai-${unique}'
  location: location
  kind: 'web'
  properties: {
    Application_Type: 'web'
    WorkspaceResourceId: logAnalytics.id
  }
}

// --- Hébergement : un plan App Service Linux mutualisé (MCP + AdminApi) --------------------
// Écart assumé vs cadrage §10 (Container Apps) : pas de pipeline d'images ni de registry à ce
// stade — le déploiement se fait par `az webapp deploy` d'un publish .NET. Container Apps
// reste la cible d'industrialisation (L9), le code n'en dépend pas.
resource plan 'Microsoft.Web/serverfarms@2023-12-01' = {
  name: '${namePrefix}-plan-${unique}'
  location: location
  sku: {
    name: appServicePlanSku
  }
  kind: 'linux'
  properties: {
    reserved: true
  }
}

var esnSettings = empty(esnName) ? [] : [
  {
    // Étage ESN de l'héritage des conventions (Produit → ESN → Client). Devient une entité
    // `ff_esn` à l'étape 2 de l'ADR-006, quand une instance servira plusieurs ESN.
    name: 'Esn__Name'
    value: esnName
  }
]

var commonAppSettings = [
  {
    // WEBSITE_RUN_FROM_PACKAGE='1' est réservé à App Service **Windows**. Sur Linux, la
    // plateforme l'ignore et continue de servir /home/site/wwwroot : les déploiements
    // partaient dans /home/data/SitePackages sans jamais atteindre l'application, qui tournait
    // sur un build figé (diagnostiqué le 19/07/2026 — la console n'était jamais servie, 404).
    // On revient donc au zip deploy standard, qui extrait bien dans /home/site/wwwroot.
    // Le rsync échouant quand le site tourne, le déploiement arrête puis redémarre le site
    // (cf. scripts/deploy-azure.ps1).
    name: 'WEBSITE_RUN_FROM_PACKAGE'
    value: '0'
  }
  {
    // Les applications sont déployées déjà compilées (dotnet publish) : pas de build Oryx.
    name: 'SCM_DO_BUILD_DURING_DEPLOYMENT'
    value: 'false'
  }
  {
    name: 'APPLICATIONINSIGHTS_CONNECTION_STRING'
    value: insights.properties.ConnectionString
  }
  {
    // Référence Key Vault : la valeur est résolue à l'exécution via l'identité managée.
    name: 'ConnectionStrings__ControlPlane'
    value: '@Microsoft.KeyVault(SecretUri=${controlPlaneSecret.properties.secretUri})'
  }
  {
    name: 'D365ConsultantAgent__Artifacts__Provider'
    value: 'AzureBlob'
  }
  {
    // Accès par IDENTITÉ MANAGÉE (rôle Storage Blob Data Contributor plus bas) : aucune clé
    // de compte n'existe côté application (I9).
    name: 'D365ConsultantAgent__Artifacts__BlobServiceUri'
    value: storage.properties.primaryEndpoints.blob
  }
  {
    name: 'D365ConsultantAgent__KeyVault__Uri'
    value: keyVault.properties.vaultUri
  }
]

// Secret de l'app registration Entra, lu par Easy Auth depuis un app setting qui n'est lui-même
// qu'une RÉFÉRENCE Key Vault (I9) : la valeur doit préexister sous « EntraConsole--ClientSecret ».
var entraAppSettings = empty(entraClientId) ? [] : [
  {
    name: 'MICROSOFT_PROVIDER_AUTHENTICATION_SECRET'
    value: '@Microsoft.KeyVault(VaultName=${keyVault.name};SecretName=EntraConsole--ClientSecret)'
  }
]

// Réglages Dataverse du MCP : dans le TEMPLATE, sinon un redéploiement les efface (constaté
// le 19/07). Le secret reste un pointeur Key Vault résolu par l'identité managée.
// Auth Entra du serveur MCP (I7, F-602) : il devient un **resource server** OAuth 2.1 — il valide
// des jetons émis par Entra, il n'en émet jamais. Vide = DevAuth, réservé au poste de dev.
var mcpAuthSettings = empty(mcpEntraClientId) ? [] : [
  {
    name: 'D365ConsultantAgent__Auth__Mode'
    value: 'Entra'
  }
  {
    // Identifiant de ressource : c'est l'audience attendue dans les jetons. Un jeton émis pour
    // une autre API est refusé ici (rejeu de jeton).
    // L'identifiant de ressource doit être l'URL **complète** que l'utilisateur saisit dans son
    // client MCP, terminaison `/mcp` comprise, sinon le client ne reconnaît pas la ressource
    // annoncée. Cette URL doit AUSSI être déclarée en Application ID URI sur l'app registration,
    // sans quoi Entra refuse la demande de jeton (AADSTS9010010).
    name: 'D365ConsultantAgent__Auth__ServerUrl'
    value: 'https://${mcpAppName}.azurewebsites.net/mcp'
  }
  {
    name: 'D365ConsultantAgent__Auth__Authority'
    value: '${environment().authentication.loginEndpoint}${subscription().tenantId}/v2.0'
  }
  {
    // Client par défaut pour les clients MCP qui ne peuvent pas transmettre d'en-tête HTTP
    // personnalisé (Claude, ChatGPT : leur interface de connecteur n'expose qu'une URL).
    // Provisoire : le choix explicite du client viendra avec F-605.
    name: 'D365ConsultantAgent__DefaultTenant'
    value: defaultTenant
  }
  {
    name: 'AzureAd__Instance'
    value: environment().authentication.loginEndpoint
  }
  {
    name: 'AzureAd__TenantId'
    value: subscription().tenantId
  }
  {
    name: 'AzureAd__ClientId'
    value: mcpEntraClientId
  }
]

// Restitution Azure DevOps (F-606). Le serveur hébergé n'a ni `git` ni copie de travail : la
// livraison passe par l'API REST d'Azure DevOps. Le PAT n'est pas un paramètre — il doit
// préexister en Key Vault sous « Ado--Pat » et n'est référencé que par URI (I9).
var adoSettings = empty(adoOrgUrl) ? [] : [
  {
    name: 'Ado__OrgUrl'
    value: adoOrgUrl
  }
  {
    name: 'Ado__Project'
    value: adoProject
  }
  {
    name: 'Ado__Repo'
    value: adoRepo
  }
  {
    name: 'Ado__DeliveryState'
    value: adoDeliveryState
  }
  {
    name: 'Ado__Pat'
    value: '@Microsoft.KeyVault(VaultName=${keyVault.name};SecretName=Ado--Pat)'
  }
]

var dataverseSettings = empty(dataverseUrl) ? [] : [
  {
    name: 'Dataverse__Url'
    value: dataverseUrl
  }
  {
    name: 'Dataverse__AuthMode'
    value: 'ClientSecret'
  }
  {
    name: 'Dataverse__ClientId'
    value: dataverseClientId
  }
  {
    name: 'Dataverse__TenantId'
    value: dataverseTenantId
  }
  {
    name: 'Dataverse__ClientSecret'
    value: '@Microsoft.KeyVault(VaultName=${keyVault.name};SecretName=Dataverse--ClientSecret)'
  }
]

resource mcpApp 'Microsoft.Web/sites@2023-12-01' = {
  name: mcpAppName
  location: location
  identity: {
    type: 'SystemAssigned'
  }
  properties: {
    serverFarmId: plan.id
    httpsOnly: true
    siteConfig: {
      linuxFxVersion: 'DOTNETCORE|8.0'
      // Commande explicite : le publish embarque plusieurs runtimeconfig.json (projets
      // référencés), Oryx ne peut pas deviner l'assembly à lancer et retombe sinon sur la
      // page par défaut d'App Service.
      appCommandLine: 'dotnet D365ConsultantAgent.Mcp.dll'
      alwaysOn: true
      ftpsState: 'Disabled'
      minTlsVersion: '1.2'
      healthCheckPath: '/healthz'
      appSettings: union(commonAppSettings, dataverseSettings, mcpAuthSettings, esnSettings, adoSettings)
    }
  }
}

resource adminApi 'Microsoft.Web/sites@2023-12-01' = {
  name: adminApiName
  location: location
  identity: {
    type: 'SystemAssigned'
  }
  properties: {
    serverFarmId: plan.id
    httpsOnly: true
    siteConfig: {
      linuxFxVersion: 'DOTNETCORE|8.0'
      appCommandLine: 'dotnet D365ConsultantAgent.AdminApi.dll'
      alwaysOn: true
      ftpsState: 'Disabled'
      minTlsVersion: '1.2'
      healthCheckPath: '/healthz'
      appSettings: union(commonAppSettings, entraAppSettings, esnSettings)
    }
  }
}

// --- Auth Entra sur l'AdminApi + console : Easy Auth, aucune ligne de code applicatif -----
// L'hôte sert AUSSI la console (wwwroot) : une visite anonyme est donc redirigée vers la
// connexion Entra plutôt que de renvoyer une page blanche 401. La console appelle son API en
// même origine, avec le cookie de session — aucun secret client n'est nécessaire.
resource adminApiAuth 'Microsoft.Web/sites/config@2023-12-01' = if (!empty(entraClientId)) {
  parent: adminApi
  name: 'authsettingsV2'
  properties: {
    platform: {
      enabled: true
    }
    globalValidation: {
      requireAuthentication: true
      // La plateforme renvoie 401 aux requêtes non authentifiées, y compris quand on lui
      // demande de rediriger (comportement constaté le 19/07/2026) : on l'assume donc
      // explicitement — c'est aussi la réponse correcte pour un appel d'API. Une seule page
      // publique, /start.html, amorce la connexion Entra pour les humains (aucune donnée).
      unauthenticatedClientAction: 'Return401'
      excludedPaths: [
        '/start.html'
        '/healthz'
      ]
    }
    identityProviders: {
      azureActiveDirectory: {
        enabled: true
        registration: {
          openIdIssuer: '${environment().authentication.loginEndpoint}${subscription().tenantId}/v2.0'
          clientId: entraClientId
          clientSecretSettingName: 'MICROSOFT_PROVIDER_AUTHENTICATION_SECRET'
        }
        validation: {
          allowedAudiences: [
            'api://${entraClientId}'
            entraClientId
          ]
        }
      }
    }
    login: {
      tokenStore: {
        enabled: true
      }
    }
  }
}

// La console n'a plus de ressource dédiée : elle est servie par l'AdminApi (cf. F-601 et
// README). Écart assumé vs cadrage §10 — une seule frontière d'authentification, la même
// origine, une ressource de moins.

// --- RBAC : identités managées → Key Vault (lecture) et Storage (données blob) -------------
var keyVaultSecretsUser = subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '4633458b-17de-408a-b874-0445c86b69e6')
var keyVaultSecretsOfficer = subscriptionResourceId('Microsoft.Authorization/roleDefinitions', 'b86a8fe4-44ce-4948-aee5-eccb2c155cd7')
var storageBlobDataContributor = subscriptionResourceId('Microsoft.Authorization/roleDefinitions', 'ba92f5b4-2d11-453d-a403-e96b0029c9fe')

resource mcpKeyVaultAccess 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  scope: keyVault
  name: guid(keyVault.id, mcpApp.id, 'kv-secrets-user')
  properties: {
    roleDefinitionId: keyVaultSecretsUser
    principalId: mcpApp.identity.principalId
    principalType: 'ServicePrincipal'
  }
}

resource adminApiKeyVaultAccess 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  scope: keyVault
  name: guid(keyVault.id, adminApi.id, 'kv-secrets-user')
  properties: {
    roleDefinitionId: keyVaultSecretsUser
    principalId: adminApi.identity.principalId
    principalType: 'ServicePrincipal'
  }
}

// L'humain administrateur gère les secrets clients depuis le portail / la console.
resource adminKeyVaultAccess 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  scope: keyVault
  name: guid(keyVault.id, adminObjectId, 'kv-secrets-officer')
  properties: {
    roleDefinitionId: keyVaultSecretsOfficer
    principalId: adminObjectId
    principalType: 'User'
  }
}

resource mcpStorageAccess 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  scope: storage
  name: guid(storage.id, mcpApp.id, 'blob-contributor')
  properties: {
    roleDefinitionId: storageBlobDataContributor
    principalId: mcpApp.identity.principalId
    principalType: 'ServicePrincipal'
  }
}

resource adminApiStorageAccess 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  scope: storage
  name: guid(storage.id, adminApi.id, 'blob-contributor')
  properties: {
    roleDefinitionId: storageBlobDataContributor
    principalId: adminApi.identity.principalId
    principalType: 'ServicePrincipal'
  }
}

output mcpUrl string = 'https://${mcpApp.properties.defaultHostName}'
output adminApiUrl string = 'https://${adminApi.properties.defaultHostName}'
output consoleUrl string = 'https://${adminApi.properties.defaultHostName}/start.html'
output keyVaultUri string = keyVault.properties.vaultUri
output postgresFqdn string = postgres.properties.fullyQualifiedDomainName
output storageAccountName string = storage.name
output mcpPrincipalId string = mcpApp.identity.principalId
output adminApiPrincipalId string = adminApi.identity.principalId
