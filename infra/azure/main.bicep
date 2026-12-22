@description('Name of the dedicated Travel Static Web App.')
param siteName string = 'travel-web'

@description('Azure region for the managed API.')
param location string = resourceGroup().location

resource site 'Microsoft.Web/staticSites@2025-03-01' = {
  name: siteName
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

output defaultHostname string = site.properties.defaultHostname
