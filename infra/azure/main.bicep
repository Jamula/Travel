@description('Name of the dedicated Travel Static Web App.')
param siteName string = 'travel-web'

@description('Name of the dedicated Free preview Static Web App.')
param previewSiteName string = 'travel-web-preview'

@description('Resources to deploy: both for initial provisioning, or only the selected environment for role configuration.')
@allowed([
  'both'
  'production'
  'preview'
])
param deploymentEnvironment string = 'both'

@description('Azure region for the managed API.')
param location string = resourceGroup().location

@description('Globally unique Cosmos DB account name.')
param cosmosAccountName string = 'travel-${uniqueString(resourceGroup().id)}'

@description('Travel Cosmos database and container names.')
param cosmosDatabaseName string = 'travel'
param cosmosContainerName string = 'data'
param previewCosmosContainerName string = 'preview-data'

@description('Use the subscription Free Tier allowance. Set false only with explicit paid-cost approval.')
param enableCosmosFreeTier bool = true

@description('Hard cap for provisioned Cosmos throughput; 1000 RU/s fits the Free Tier allowance.')
@minValue(400)
@maxValue(1000)
param cosmosThroughput int = 1000

@description('Optional Microsoft Entra object ID for the API service principal or managed identity that accesses Cosmos.')
param cosmosPrincipalId string = ''

@description('Optional Microsoft Entra object ID for the separate preview API service principal.')
param previewCosmosPrincipalId string = ''

var deployProduction = deploymentEnvironment != 'preview'
var deployPreview = deploymentEnvironment != 'production'

var cosmosIndexingPolicy = {
  automatic: true
  indexingMode: 'consistent'
  includedPaths: [
    {
      path: '/*'
    }
  ]
  excludedPaths: [
    {
      path: '/data/?'
    }
  ]
  compositeIndexes: [
    [
      { path: '/type', order: 'ascending' }
      { path: '/reminderState', order: 'ascending' }
      { path: '/reminderDueAt', order: 'ascending' }
      { path: '/reminderId', order: 'ascending' }
    ]
    [
      { path: '/type', order: 'ascending' }
      { path: '/reminderState', order: 'ascending' }
      { path: '/reminderClaimedAt', order: 'ascending' }
      { path: '/reminderId', order: 'ascending' }
    ]
    [
      { path: '/type', order: 'ascending' }
      { path: '/tripId', order: 'ascending' }
      { path: '/reminderState', order: 'ascending' }
      { path: '/reminderDueAt', order: 'ascending' }
      { path: '/reminderId', order: 'ascending' }
    ]
    [
      { path: '/type', order: 'ascending' }
      { path: '/tripId', order: 'ascending' }
      { path: '/reminderState', order: 'ascending' }
      { path: '/reminderClaimedAt', order: 'ascending' }
      { path: '/reminderId', order: 'ascending' }
    ]
    [
      { path: '/type', order: 'ascending' }
      { path: '/tripId', order: 'ascending' }
      { path: '/collaborationActor', order: 'ascending' }
      { path: '/collaborationCreatedAt', order: 'ascending' }
      { path: '/collaborationId', order: 'ascending' }
    ]
  ]
}

resource site 'Microsoft.Web/staticSites@2024-11-01' existing = {
  name: siteName
}

resource previewSite 'Microsoft.Web/staticSites@2024-11-01' = if (deployPreview) {
  name: previewSiteName
  location: location
  sku: {
    name: 'Free'
    tier: 'Free'
  }
  tags: {
    project: 'Travel'
    repository: 'Jamula/Travel'
  }
  properties: {}
}

resource cosmos 'Microsoft.DocumentDB/databaseAccounts@2025-04-15' = {
  name: cosmosAccountName
  location: location
  kind: 'GlobalDocumentDB'
  properties: {
    databaseAccountOfferType: 'Standard'
    disableLocalAuth: true
    enableFreeTier: enableCosmosFreeTier
    publicNetworkAccess: 'Enabled'
    consistencyPolicy: {
      defaultConsistencyLevel: 'Session'
    }
    locations: [
      {
        locationName: location
        failoverPriority: 0
        isZoneRedundant: false
      }
    ]
    capacity: {
      totalThroughputLimit: cosmosThroughput
    }
  }
  tags: {
    project: 'Travel'
    repository: 'Jamula/Travel'
  }
}

resource database 'Microsoft.DocumentDB/databaseAccounts/sqlDatabases@2025-04-15' = {
  parent: cosmos
  name: cosmosDatabaseName
  properties: {
    resource: {
      id: cosmosDatabaseName
    }
    options: {
      throughput: cosmosThroughput
    }
  }
}

resource container 'Microsoft.DocumentDB/databaseAccounts/sqlDatabases/containers@2025-04-15' = if (deployProduction) {
  parent: database
  name: cosmosContainerName
  properties: {
    resource: {
      id: cosmosContainerName
      partitionKey: {
        paths: ['/partitionKey']
        kind: 'Hash'
        version: 2
      }
      indexingPolicy: cosmosIndexingPolicy
    }
  }
}

resource previewContainer 'Microsoft.DocumentDB/databaseAccounts/sqlDatabases/containers@2025-04-15' = if (deployPreview) {
  parent: database
  name: previewCosmosContainerName
  properties: {
    resource: {
      id: previewCosmosContainerName
      partitionKey: {
        paths: ['/partitionKey']
        kind: 'Hash'
        version: 2
      }
      indexingPolicy: cosmosIndexingPolicy
    }
  }
}

resource dataRole 'Microsoft.DocumentDB/databaseAccounts/sqlRoleAssignments@2025-04-15' = if (deployProduction && !empty(cosmosPrincipalId)) {
  parent: cosmos
  name: guid(site.id, cosmos.id, 'travel-data-contributor')
  properties: {
    principalId: cosmosPrincipalId
    roleDefinitionId: '${cosmos.id}/sqlRoleDefinitions/00000000-0000-0000-0000-000000000002'
    scope: '${cosmos.id}/dbs/${cosmosDatabaseName}/colls/${cosmosContainerName}'
  }
  dependsOn: [
    container
  ]
}

resource previewDataRole 'Microsoft.DocumentDB/databaseAccounts/sqlRoleAssignments@2025-04-15' = if (deployPreview && !empty(previewCosmosPrincipalId)) {
  parent: cosmos
  name: guid(previewSite.id, cosmos.id, 'travel-preview-data-contributor')
  properties: {
    principalId: previewCosmosPrincipalId
    roleDefinitionId: '${cosmos.id}/sqlRoleDefinitions/00000000-0000-0000-0000-000000000002'
    scope: '${cosmos.id}/dbs/${cosmosDatabaseName}/colls/${previewCosmosContainerName}'
  }
  dependsOn: [
    previewContainer
  ]
}

output defaultHostname string = deployProduction ? site.properties.defaultHostname : ''
output previewHostname string = deployPreview ? previewSite!.properties.defaultHostname : ''
output cosmosEndpoint string = cosmos.properties.documentEndpoint
output cosmosDatabase string = cosmosDatabaseName
output cosmosContainer string = cosmosContainerName
output previewCosmosContainer string = previewCosmosContainerName
output cosmosPrincipalId string = cosmosPrincipalId
output previewCosmosPrincipalId string = previewCosmosPrincipalId
