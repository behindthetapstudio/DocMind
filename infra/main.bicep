// DocMind on Azure: everything in one file, so you can read it top to bottom.
// Deploy:  ./scripts/azure-live.sh deploy   (or: az deployment group create -g rg-docmind -f infra/main.bicep -p suffix=<5 letters>)
//
// Cost: free tiers wherever one exists (AI Search, Document Intelligence, Language, Content Safety, Cosmos DB,
// Functions, Container Apps). Azure OpenAI has no free tier: it's pay per token, a few paise per question
// with gpt-4.1-mini. Delete the resource group when you're done:  az group delete -n rg-docmind --yes

@description('Short unique suffix, e.g. "k3x9q". Keeps global names unique.')
param suffix string
param location string = resourceGroup().location

@description('Azure OpenAI region. Pick one where your subscription has quota for both models (Episode 14).')
param openAiLocation string = 'eastus'

@description('Content Safety (Prompt Shields) isn\'t offered in every region (StreamForge, Episode 17).')
param safetyLocation string = 'eastus'

@description('Thousands of tokens per minute for each model deployment. Small on purpose: a rate limit is also a spending limit.')
param chatCapacity int = 30
param embeddingCapacity int = 60

@description('GitHub user/org whose public GHCR image we run (ghcr.io/<owner>/docmind-web).')
param imageOwner string = 'behindthetapstudio'
param imageTag string = 'latest'

@description('Free tiers allow one per subscription. Set false if you already use Cosmos DB\'s elsewhere.')
param cosmosFreeTier bool = true

var name = 'docmind'
var tags = { project: 'DocMind', course: 'Behind the Tap' }

// ───────────────────────────── identity + monitoring (Episodes 14, 16) ─────────────────────────────

resource id 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' = {
  name: 'id-${name}-${suffix}'
  location: location
  tags: tags
}

resource logs 'Microsoft.OperationalInsights/workspaces@2023-09-01' = {
  name: 'log-${name}-${suffix}'
  location: location
  tags: tags
  properties: { sku: { name: 'PerGB2018' }, retentionInDays: 30, workspaceCapping: { dailyQuotaGb: 1 } }
}

resource appInsights 'Microsoft.Insights/components@2020-02-02' = {
  name: 'appi-${name}-${suffix}'
  location: location
  kind: 'web'
  tags: tags
  properties: { Application_Type: 'web', WorkspaceResourceId: logs.id }
}

// ───────────────────────────── Storage: files + the ingest queue (Episodes 2, 7) ─────────────────────────────

resource storage 'Microsoft.Storage/storageAccounts@2023-05-01' = {
  name: 'st${name}${suffix}'
  location: location
  tags: tags
  sku: { name: 'Standard_LRS' }
  kind: 'StorageV2'
  properties: { allowBlobPublicAccess: false, allowSharedKeyAccess: false, minimumTlsVersion: 'TLS1_2' }   // Entra ID only: no account keys
}

resource blobService 'Microsoft.Storage/storageAccounts/blobServices@2023-05-01' = {
  parent: storage
  name: 'default'
}

resource documents 'Microsoft.Storage/storageAccounts/blobServices/containers@2023-05-01' = {
  parent: blobService
  name: 'documents'                      // private: files are only ever read by our own code
}

resource deployments 'Microsoft.Storage/storageAccounts/blobServices/containers@2023-05-01' = {
  parent: blobService
  name: 'function-deployments'
}

resource queueService 'Microsoft.Storage/storageAccounts/queueServices@2023-05-01' = {
  parent: storage
  name: 'default'
}

resource ingestQueue 'Microsoft.Storage/storageAccounts/queueServices/queues@2023-05-01' = {
  parent: queueService
  name: 'ingest'
}

resource poisonQueue 'Microsoft.Storage/storageAccounts/queueServices/queues@2023-05-01' = {
  parent: queueService
  name: 'ingest-poison'                  // where messages go after maxDequeueCount failed tries (host.json)
}

// ───────────────────────────── Cosmos DB: documents, chats, usage (Episodes 2, 10, 15) ─────────────────────────────

resource cosmos 'Microsoft.DocumentDB/databaseAccounts@2024-11-15' = {
  name: 'cosmos-${name}-${suffix}'
  location: location
  tags: tags
  kind: 'GlobalDocumentDB'
  properties: {
    databaseAccountOfferType: 'Standard'
    enableFreeTier: cosmosFreeTier       // 1000 RU/s + 25 GB free, forever
    disableLocalAuth: true               // Entra ID only
    locations: [ { locationName: location, failoverPriority: 0 } ]
    consistencyPolicy: { defaultConsistencyLevel: 'Session' }
  }
}

resource cosmosDb 'Microsoft.DocumentDB/databaseAccounts/sqlDatabases@2024-11-15' = {
  parent: cosmos
  name: 'docmind'
  properties: { resource: { id: 'docmind' }, options: { throughput: 1000 } }   // shared by all three containers
}

resource docsContainer 'Microsoft.DocumentDB/databaseAccounts/sqlDatabases/containers@2024-11-15' = {
  parent: cosmosDb
  name: 'documents'
  properties: { resource: { id: 'documents', partitionKey: { paths: [ '/id' ], kind: 'Hash' } } }
}

resource turnsContainer 'Microsoft.DocumentDB/databaseAccounts/sqlDatabases/containers@2024-11-15' = {
  parent: cosmosDb
  name: 'turns'
  // defaultTtl -1: time to live is on, and each item sets its own "ttl" (30 days for a chat turn).
  properties: { resource: { id: 'turns', partitionKey: { paths: [ '/ConversationId' ], kind: 'Hash' }, defaultTtl: -1 } }
}

resource usageContainer 'Microsoft.DocumentDB/databaseAccounts/sqlDatabases/containers@2024-11-15' = {
  parent: cosmosDb
  name: 'usage'
  properties: { resource: { id: 'usage', partitionKey: { paths: [ '/id' ], kind: 'Hash' } } }
}

// ───────────────────────────── Azure OpenAI: the two models (Episodes 5, 8) ─────────────────────────────

resource openai 'Microsoft.CognitiveServices/accounts@2024-10-01' = {
  name: 'oai-${name}-${suffix}'
  location: openAiLocation
  tags: tags
  kind: 'OpenAI'
  sku: { name: 'S0' }
  properties: {
    customSubDomainName: 'oai-${name}-${suffix}'   // needed for Entra ID sign-in
    disableLocalAuth: true                          // no API keys: managed identity only
    publicNetworkAccess: 'Enabled'
  }
}

resource chatModel 'Microsoft.CognitiveServices/accounts/deployments@2024-10-01' = {
  parent: openai
  name: 'gpt-4.1-mini'
  sku: { name: 'GlobalStandard', capacity: chatCapacity }
  properties: { model: { format: 'OpenAI', name: 'gpt-4.1-mini', version: '2025-04-14' } }
}

resource embeddingModel 'Microsoft.CognitiveServices/accounts/deployments@2024-10-01' = {
  parent: openai
  name: 'text-embedding-3-small'
  sku: { name: 'GlobalStandard', capacity: embeddingCapacity }
  properties: { model: { format: 'OpenAI', name: 'text-embedding-3-small', version: '1' } }
  dependsOn: [ chatModel ]                          // one deployment at a time on the same account
}

// ───────────────────────────── AI services on free tiers (Episodes 3, 6, 11, 12) ─────────────────────────────

resource search 'Microsoft.Search/searchServices@2024-06-01-preview' = {
  name: 'srch-${name}-${suffix}'
  location: location
  tags: tags
  sku: { name: 'free' }                  // 50 MB, 3 indexes, one free service per subscription
  properties: { disableLocalAuth: true } // role-based access only
}

resource docIntel 'Microsoft.CognitiveServices/accounts@2024-10-01' = {
  name: 'di-${name}-${suffix}'
  location: location
  tags: tags
  kind: 'FormRecognizer'
  sku: { name: 'F0' }                    // 500 pages a month free (only the first 2 pages of each document)
  properties: { customSubDomainName: 'di-${name}-${suffix}', disableLocalAuth: true, publicNetworkAccess: 'Enabled' }
}

resource language 'Microsoft.CognitiveServices/accounts@2024-10-01' = {
  name: 'lang-${name}-${suffix}'
  location: location
  tags: tags
  kind: 'TextAnalytics'
  sku: { name: 'F0' }                    // 5,000 text records a month free
  properties: { customSubDomainName: 'lang-${name}-${suffix}', disableLocalAuth: true, publicNetworkAccess: 'Enabled' }
}

resource safety 'Microsoft.CognitiveServices/accounts@2024-10-01' = {
  name: 'cs-${name}-${suffix}'
  location: safetyLocation
  tags: tags
  kind: 'ContentSafety'
  sku: { name: 'F0' }                    // 5,000 calls a month free
  properties: { customSubDomainName: 'cs-${name}-${suffix}', disableLocalAuth: true, publicNetworkAccess: 'Enabled' }
}

// ───────────────────────────── settings shared by the web app and the Functions ─────────────────────────────

var settings = [
  { name: 'AZURE_CLIENT_ID', value: id.properties.clientId }
  { name: 'APPLICATIONINSIGHTS_CONNECTION_STRING', value: appInsights.properties.ConnectionString }
  { name: 'Cosmos__Endpoint', value: cosmos.properties.documentEndpoint }
  { name: 'Storage__BlobEndpoint', value: storage.properties.primaryEndpoints.blob }
  { name: 'Storage__QueueEndpoint', value: storage.properties.primaryEndpoints.queue }
  { name: 'OpenAI__Endpoint', value: openai.properties.endpoint }
  { name: 'OpenAI__ChatDeployment', value: chatModel.name }
  { name: 'OpenAI__EmbeddingDeployment', value: embeddingModel.name }
  { name: 'Search__Endpoint', value: 'https://${search.name}.search.windows.net' }
  { name: 'DocumentIntelligence__Endpoint', value: docIntel.properties.endpoint }
  { name: 'Language__Endpoint', value: language.properties.endpoint }
  { name: 'ContentSafety__Endpoint', value: safety.properties.endpoint }
  { name: 'Pii__Allow__0', value: 'hr@hoysalacycleworks.example' }
  { name: 'Pii__Allow__1', value: '+91 98450 12345' }
  { name: 'Pii__Allow__2', value: 'support@hoysalacycleworks.example' }
  { name: 'Pii__Allow__3', value: 'ethics@hoysalacycleworks.example' }
]

// ───────────────────────────── Functions: the ingestion pipeline (Episode 7) ─────────────────────────────

resource plan 'Microsoft.Web/serverfarms@2024-04-01' = {
  name: 'plan-${name}-${suffix}'
  location: location
  tags: tags
  kind: 'functionapp'
  sku: { name: 'FC1', tier: 'FlexConsumption' }
  properties: { reserved: true }
}

resource functions 'Microsoft.Web/sites@2024-04-01' = {
  name: 'func-${name}-${suffix}'
  location: location
  tags: tags
  kind: 'functionapp,linux'
  identity: { type: 'UserAssigned', userAssignedIdentities: { '${id.id}': {} } }
  properties: {
    serverFarmId: plan.id
    httpsOnly: true
    functionAppConfig: {
      deployment: { storage: {
        type: 'blobContainer'
        value: '${storage.properties.primaryEndpoints.blob}function-deployments'
        authentication: { type: 'UserAssignedIdentity', userAssignedIdentityResourceId: id.id }
      } }
      scaleAndConcurrency: { maximumInstanceCount: 40, instanceMemoryMB: 2048 }
      runtime: { name: 'dotnet-isolated', version: '10.0' }
    }
    siteConfig: {
      appSettings: concat(settings, [
        { name: 'AzureWebJobsStorage__accountName', value: storage.name }
        { name: 'AzureWebJobsStorage__credential', value: 'managedidentity' }
        { name: 'AzureWebJobsStorage__clientId', value: id.properties.clientId }
        // The queue trigger's connection, by identity: "IngestQueue" in [QueueTrigger(Connection = "IngestQueue")]
        { name: 'IngestQueue__queueServiceUri', value: storage.properties.primaryEndpoints.queue }
        { name: 'IngestQueue__credential', value: 'managedidentity' }
        { name: 'IngestQueue__clientId', value: id.properties.clientId }
      ])
    }
  }
  dependsOn: [ blobRole, queueRole, cosmosRole, openaiRole, searchDataRole, searchServiceRole, diRole, languageRole, safetyRole, deployments ]
}

// ───────────────────────────── Container Apps: the web app (Episode 14) ─────────────────────────────

resource env 'Microsoft.App/managedEnvironments@2024-03-01' = {
  name: 'cae-${name}-${suffix}'
  location: location
  tags: tags
  properties: {
    workloadProfiles: [ { name: 'Consumption', workloadProfileType: 'Consumption' } ]
    appLogsConfiguration: {
      destination: 'log-analytics'
      logAnalyticsConfiguration: { customerId: logs.properties.customerId, sharedKey: logs.listKeys().primarySharedKey }
    }
  }
}

resource web 'Microsoft.App/containerApps@2024-03-01' = {
  name: 'ca-dm-web'
  location: location
  tags: tags
  identity: { type: 'UserAssigned', userAssignedIdentities: { '${id.id}': {} } }
  properties: {
    environmentId: env.id
    workloadProfileName: 'Consumption'
    configuration: {
      activeRevisionsMode: 'Single'      // sticky sessions only work with one active revision (StreamForge, Episode 17)
      ingress: { external: true, targetPort: 8080, transport: 'auto', stickySessions: { affinity: 'sticky' } }   // Blazor Server keeps a live connection per tab
    }
    template: {
      containers: [ {
        name: 'web'
        image: 'ghcr.io/${imageOwner}/docmind-web:${imageTag}'
        resources: { cpu: json('0.5'), memory: '1Gi' }
        env: settings
      } ]
      scale: { minReplicas: 0, maxReplicas: 2 }
    }
  }
  dependsOn: [ blobRole, queueRole, cosmosRole, openaiRole, searchDataRole, searchServiceRole, diRole, languageRole, safetyRole ]
}

// ───────────────────────────── who may do what (Episode 14) ─────────────────────────────

var principal = id.properties.principalId
func roleId(guidValue string) string => subscriptionResourceId('Microsoft.Authorization/roleDefinitions', guidValue)

resource blobRole 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  scope: storage
  name: guid(storage.id, id.id, 'blob-owner')
  properties: { principalId: principal, principalType: 'ServicePrincipal', roleDefinitionId: roleId('b7e6dc6d-f1e8-4753-8033-0f276bb0955b') }   // Storage Blob Data Owner
}

resource queueRole 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  scope: storage
  name: guid(storage.id, id.id, 'queue-contributor')
  properties: { principalId: principal, principalType: 'ServicePrincipal', roleDefinitionId: roleId('974c5e8b-45b9-4653-ba55-5f855dd0fb88') }   // Storage Queue Data Contributor
}

resource openaiRole 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  scope: openai
  name: guid(openai.id, id.id, 'openai-user')
  properties: { principalId: principal, principalType: 'ServicePrincipal', roleDefinitionId: roleId('5e0bd9bd-7b93-4f28-af87-19fc36ad61bd') }   // Cognitive Services OpenAI User
}

resource searchDataRole 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  scope: search
  name: guid(search.id, id.id, 'index-data')
  properties: { principalId: principal, principalType: 'ServicePrincipal', roleDefinitionId: roleId('8ebe5a00-799e-43f5-93ac-243d3dce84a7') }   // Search Index Data Contributor
}

resource searchServiceRole 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  scope: search
  name: guid(search.id, id.id, 'service-contributor')
  properties: { principalId: principal, principalType: 'ServicePrincipal', roleDefinitionId: roleId('7ca78c08-252a-4471-8644-bb5ff32d4ba0') }   // Search Service Contributor: creates the index
}

resource diRole 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  scope: docIntel
  name: guid(docIntel.id, id.id, 'cs-user')
  properties: { principalId: principal, principalType: 'ServicePrincipal', roleDefinitionId: roleId('a97b65f3-24c7-4388-baec-2e87135dc908') }   // Cognitive Services User
}

resource languageRole 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  scope: language
  name: guid(language.id, id.id, 'cs-user')
  properties: { principalId: principal, principalType: 'ServicePrincipal', roleDefinitionId: roleId('a97b65f3-24c7-4388-baec-2e87135dc908') }
}

resource safetyRole 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  scope: safety
  name: guid(safety.id, id.id, 'cs-user')
  properties: { principalId: principal, principalType: 'ServicePrincipal', roleDefinitionId: roleId('a97b65f3-24c7-4388-baec-2e87135dc908') }
}

// Cosmos DB data access uses its own role system (built-in "Data Contributor").
resource cosmosRole 'Microsoft.DocumentDB/databaseAccounts/sqlRoleAssignments@2024-11-15' = {
  parent: cosmos
  name: guid(cosmos.id, id.id, 'data-contributor')
  properties: {
    principalId: principal
    roleDefinitionId: '${cosmos.id}/sqlRoleDefinitions/00000000-0000-0000-0000-000000000002'
    scope: cosmos.id
  }
}

output webUrl string = 'https://${web.properties.configuration.ingress.fqdn}'
output functionApp string = functions.name
output openAiName string = openai.name
output searchName string = search.name
