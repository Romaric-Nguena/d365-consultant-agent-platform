// Règles d'alerte Azure Monitor sur la télémétrie MCP (proposition #30, volet Azure de F-903).
//
// F-903 a livré l'alerting **in-console** (calculé depuis le journal : client suspendu qui écrit,
// pics de refus). Ce fichier ajoute le volet **Azure** : des règles qui préviennent par e-mail sans
// que personne n'ait à ouvrir la console.
//
// Table `AppEvents` et non `customEvents` : cet App Insights est **adossé à Log Analytics**, dont
// le schéma diffère de celui d'App Insights classique. Vérifié contre le vrai workspace — la
// première rédaction, en `customEvents`, échouait avec une erreur sémantique.
//
// Les requêtes portent sur ce que la télémétrie émet RÉELLEMENT (F-901,
// `ApplicationInsightsToolTelemetrySink`) : un événement `mcp_tool_call` par appel de tool, avec
// `tool`, `outcome` (Success/Refused/Error), `tenant`, et la mesure `latencyMs`.
//
// ⚠️ Déployé séparément de main.bicep : ces règles ont un coût mensuel par règle, et leur pertinence
//    dépend de seuils qu'on ne connaît qu'avec du trafic réel. On les active quand on le décide.

@description('Nom de la ressource Application Insights (adossée à Log Analytics).')
param appInsightsName string

@description('Adresse e-mail qui reçoit les alertes.')
param alertEmail string

@description('Préfixe des ressources créées.')
param prefix string = 'd365agent'

@description('Activer les règles. À false, elles sont créées mais désactivées (utile pour préparer sans être notifié).')
param enabled bool = true

@description('''
Créer les règles d'alerte. À false, seul le **groupe d'action** est déployé — il est gratuit, alors
qu'Azure facture les règles d'alerte à la règle et au mois. Je n'ai pas pu établir qu'une règle
**désactivée** échappe à cette facturation : dans le doute, ne pas la créer est le seul choix qui
garantit un coût nul (consigne du donneur d'ordre, 28/07). Basculer à true suffira ensuite.
''')
param deployRules bool = true

resource appInsights 'Microsoft.Insights/components@2020-02-02' existing = {
  name: appInsightsName
}

// Groupe d'action : e-mail seul. Pas de webhook ni de SMS — l'un demanderait un point d'entrée à
// maintenir, l'autre a un coût par message.
resource actionGroup 'Microsoft.Insights/actionGroups@2023-01-01' = {
  name: '${prefix}-alerts'
  location: 'global'
  properties: {
    groupShortName: 'd365agent'
    enabled: true
    emailReceivers: [
      {
        name: 'exploitant'
        emailAddress: alertEmail
        useCommonAlertSchema: true
      }
    ]
  }
}

// ① Échec d'un tool. Un échec n'est jamais normal : contrairement à un refus, il signale un défaut
//    du produit ou de l'environnement client. Seuil à 1 — on veut le savoir dès le premier.
resource toolErrors 'Microsoft.Insights/scheduledQueryRules@2023-03-15-preview' = if (deployRules) {
  name: '${prefix}-tool-errors'
  location: resourceGroup().location
  properties: {
    displayName: 'D365ConsultantAgent — échec de tool MCP'
    description: 'Un appel de tool a échoué techniquement (outcome=Error). Un refus de gouvernance, lui, est normal et n\'est pas compté ici.'
    severity: 2
    enabled: enabled
    evaluationFrequency: 'PT15M'
    windowSize: 'PT15M'
    scopes: [appInsights.id]
    criteria: {
      allOf: [
        {
          query: '''
AppEvents
| where Name == "mcp_tool_call"
| where tostring(Properties.outcome) == "Error"
| summarize Count = count() by Tool = tostring(Properties.tool), Tenant = tostring(Properties.tenant)
'''
          timeAggregation: 'Count'
          operator: 'GreaterThanOrEqual'
          threshold: 1
          failingPeriods: {
            numberOfEvaluationPeriods: 1
            minFailingPeriodsToAlert: 1
          }
          // Regrouper par client et par tool : une alerte par couple, pas une alerte globale
          // illisible quand plusieurs clients sont actifs.
          dimensions: [
            { name: 'Tool', operator: 'Include', values: ['*'] }
            { name: 'Tenant', operator: 'Include', values: ['*'] }
          ]
        }
      ]
    }
    autoMitigate: true
    actions: {
      actionGroups: [actionGroup.id]
    }
  }
}

// ② Rafale de refus. Un refus isolé est le produit qui fonctionne (gate I2, habilitation,
//    suspension) — alerter dessus serait du bruit. Une RAFALE, elle, signale soit un agent qui
//    s'acharne, soit une configuration cassée, soit une tentative d'accès.
resource refusalBurst 'Microsoft.Insights/scheduledQueryRules@2023-03-15-preview' = if (deployRules) {
  name: '${prefix}-refusal-burst'
  location: resourceGroup().location
  properties: {
    displayName: 'D365ConsultantAgent — rafale de refus de gouvernance'
    description: 'Beaucoup de refus en peu de temps sur un même client : agent qui insiste, configuration cassée, ou accès non autorisé.'
    severity: 3
    enabled: enabled
    evaluationFrequency: 'PT15M'
    windowSize: 'PT15M'
    scopes: [appInsights.id]
    criteria: {
      allOf: [
        {
          query: '''
AppEvents
| where Name == "mcp_tool_call"
| where tostring(Properties.outcome) == "Refused"
| summarize Count = count() by Tenant = tostring(Properties.tenant)
| where Count >= 10
'''
          timeAggregation: 'Count'
          operator: 'GreaterThanOrEqual'
          threshold: 1
          failingPeriods: {
            numberOfEvaluationPeriods: 1
            minFailingPeriodsToAlert: 1
          }
          dimensions: [
            { name: 'Tenant', operator: 'Include', values: ['*'] }
          ]
        }
      ]
    }
    autoMitigate: true
    actions: {
      actionGroups: [actionGroup.id]
    }
  }
}

// ③ Latence. Le p95 plutôt que la moyenne : c'est l'expérience du consultant qui compte, pas la
//    moyenne que quelques appels rapides suffisent à maquiller. Minimum de 5 appels dans la fenêtre
//    pour qu'un unique appel lent (première connexion Dataverse, build de plugin) ne déclenche rien.
resource slowTools 'Microsoft.Insights/scheduledQueryRules@2023-03-15-preview' = if (deployRules) {
  name: '${prefix}-tool-latency'
  location: resourceGroup().location
  properties: {
    displayName: 'D365ConsultantAgent — latence anormale des tools'
    description: 'p95 de latence au-dessus de 30 s sur au moins 5 appels : le produit répond mal, avant même qu\'un utilisateur ne le signale.'
    severity: 3
    enabled: enabled
    evaluationFrequency: 'PT30M'
    windowSize: 'PT30M'
    scopes: [appInsights.id]
    criteria: {
      allOf: [
        {
          query: '''
AppEvents
| where Name == "mcp_tool_call"
| extend LatencyMs = todouble(Measurements.latencyMs)
| summarize Calls = count(), P95 = percentile(LatencyMs, 95) by Tenant = tostring(Properties.tenant)
| where Calls >= 5 and P95 > 30000
'''
          timeAggregation: 'Count'
          operator: 'GreaterThanOrEqual'
          threshold: 1
          failingPeriods: {
            numberOfEvaluationPeriods: 1
            minFailingPeriodsToAlert: 1
          }
          dimensions: [
            { name: 'Tenant', operator: 'Include', values: ['*'] }
          ]
        }
      ]
    }
    autoMitigate: true
    actions: {
      actionGroups: [actionGroup.id]
    }
  }
}

// PAS de règle « absence de heartbeat » — délibérément.
//
// Elle figurait dans la proposition #30, mais elle se déclencherait en permanence : sans client
// réel, l'absence de trafic est l'état NOMINAL. Une alerte qui crie tout le temps est pire que pas
// d'alerte du tout — on cesse de la lire, puis on cesse de lire les autres. À ajouter quand un
// trafic de référence existera.

output actionGroupId string = actionGroup.id
output ruleNames array = deployRules ? [toolErrors.name, refusalBurst.name, slowTools.name] : []
