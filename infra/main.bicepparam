using 'main.bicep'

param location = 'eastus'
param resourceGroupName = 'rg-localdependencycache'
param namePrefix = 'localdepcachedev'
// Production (Ev2) uses 'psg-localdependencycache'; a second endpoint with that name in the tenant would conflict.
param frontDoorEndpointName = 'psg-localdependencycache-dev'
