#!/bin/bash
# Ev2 shell extension: zip-deploy the LocalDependencyCache Function App code.
#
# Environment (from Parameters/DeployFunctionCode.Rollout.Parameters.json):
#   RESOURCE_GROUP        resource group Ev2 deployed the infrastructure into
#   FUNCTION_PACKAGE_SAS  read-only SAS URL for Build/functionapp.zip
# Runs as the id-localdepcache user-assigned identity (Website Contributor on the Function App).

set -euo pipefail

: "${RESOURCE_GROUP:?RESOURCE_GROUP is not set}"
: "${FUNCTION_PACKAGE_SAS:?FUNCTION_PACKAGE_SAS is not set}"

echo "Signing in with the deployment managed identity"
az login --identity --output none

# The Function App name contains a deployment-time hash; find it by its application tag.
app_name=$(az functionapp list --resource-group "$RESOURCE_GROUP" \
  --query "[?tags.application=='LocalDependencyCache'].name | [0]" --output tsv)
if [[ -z "$app_name" ]]; then
  echo "No LocalDependencyCache Function App found in resource group $RESOURCE_GROUP" >&2
  exit 1
fi
echo "Function App: $app_name"

package=$(mktemp --suffix=.zip)
trap 'rm -f "$package"' EXIT
curl --fail --silent --show-error --retry 3 --output "$package" "$FUNCTION_PACKAGE_SAS"
echo "Downloaded package: $(stat --format=%s "$package") bytes"

# Deploy through the app's OneDeploy endpoint directly. `az functionapp deployment source config-zip`
# in the Ev2 shell image predates Flex Consumption and fails with "Runtime is not supported".
scm_host=$(az functionapp show --resource-group "$RESOURCE_GROUP" --name "$app_name" \
  --query "hostNameSslStates[?hostType=='Repository'].name | [0]" --output tsv)
if [[ -z "$scm_host" ]]; then
  echo "Could not determine the deployment (SCM) host name for $app_name" >&2
  exit 1
fi
echo "Deploying to https://$scm_host/api/publish"

token=$(az account get-access-token --query accessToken --output tsv)
response=$(mktemp)
trap 'rm -f "$package" "$response"' EXIT
status=$(curl --silent --show-error --output "$response" --write-out '%{http_code}' \
  --request POST "https://$scm_host/api/publish?RemoteBuild=false" \
  --header "Authorization: Bearer $token" \
  --header "Content-Type: application/zip" \
  --data-binary "@$package")
echo "Deployment endpoint returned HTTP $status"
if [[ "$status" -lt 200 || "$status" -ge 300 ]]; then
  cat "$response" >&2
  echo >&2
  exit 1
fi

# Function indexing can lag behind a Flex Consumption deployment.
for attempt in $(seq 1 30); do
  functions=$(az functionapp function list --resource-group "$RESOURCE_GROUP" --name "$app_name" \
    --query "[].name" --output tsv)
  if grep -q "SyncCacheTimerFunction" <<< "$functions"; then
    echo "Deployed. Functions: $functions"
    exit 0
  fi
  sleep 10
done

echo "SyncCacheTimerFunction was not found after deployment" >&2
exit 1
