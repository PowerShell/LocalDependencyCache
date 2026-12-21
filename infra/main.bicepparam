using 'main.bicep'

param location = 'eastus'
param resourceGroupName = 'rg-localdependencycache'
param namePrefix = 'localdepcachedev'
// Production (Ev2) uses 'psgallery-depcache'; a second endpoint with that name in the tenant would conflict.
param frontDoorEndpointName = 'psgallery-depcache-dev'
