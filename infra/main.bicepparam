using 'main.bicep'

param location = 'westus2'
param resourceGroupName = 'rg-localdependencycache'
param namePrefix = 'ldcache'
// Production (Ev2) uses 'psgallery-depcache'; a second endpoint with that name in the tenant would conflict.
param frontDoorEndpointName = 'psgallery-depcache-dev'
