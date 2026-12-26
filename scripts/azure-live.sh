#!/bin/bash
# DocMind end to end on Azure (run in Azure Cloud Shell):  ./scripts/azure-live.sh <step>
#   quota      which regions give this subscription gpt-4.1-mini and text-embedding-3-small
#   deploy     everything in infra/main.bicep (about 10 minutes). OAI_LOC=<region> to choose the OpenAI region
#   functions  build + deploy the ingestion pipeline
#   samples    load the Hoysala Cycleworks sample documents into the running app
#   evals      run the golden questions against the app on Azure
#   status     URLs and what's in the library
#   delete     remove EVERYTHING (the resource group, then purge the soft-deleted AI accounts)
set -euo pipefail
cd "$(dirname "$0")/.."
[ -f .live.env ] || echo "SUF=$(tr -dc a-z0-9 </dev/urandom | head -c 5)" > .live.env
source .live.env
LOC=${LOC:-centralindia}; RG=${RG:-rg-docmind-live}; OWNER=${OWNER:-behindthetapstudio}; OAI_LOC=${OAI_LOC:-eastus}
FN=func-docmind-$SUF
say() { printf '\n\e[1;36m▶ %s\e[0m\n' "$*"; }
ok()  { printf '\e[32m✔ %s\e[0m\n' "$*"; }
out() { az deployment group show -g $RG -n docmind --query "properties.outputs.$1.value" -o tsv; }
az config set extension.use_dynamic_install=yes_without_prompt core.only_show_errors=true -o none 2>/dev/null

case "${1:-}" in
quota)
  for l in eastus eastus2 swedencentral southindia; do
    echo "== $l"
    az cognitiveservices usage list -l $l --query "[?limit>\`0\` && (ends_with(name.value,'GlobalStandard.gpt4.1-mini') || ends_with(name.value,'GlobalStandard.text-embedding-3-small'))].[name.value, currentValue, limit]" -o tsv
  done ;;
deploy)
  say "Resource group $RG in $LOC (suffix $SUF), Azure OpenAI in $OAI_LOC"
  az group create -n $RG -l $LOC --tags project=docmind -o none && ok "$RG"
  for p in Microsoft.App Microsoft.OperationalInsights Microsoft.DocumentDB Microsoft.CognitiveServices Microsoft.Search \
           Microsoft.Storage Microsoft.Web Microsoft.ManagedIdentity; do
    az provider register -n $p -o none; done
  say "Bicep: OpenAI, AI Search, Document Intelligence, Language, Content Safety, Cosmos DB, Functions, Container Apps"
  az deployment group create -g $RG -n docmind -f infra/main.bicep \
     -p suffix=$SUF imageOwner=$OWNER openAiLocation=$OAI_LOC cosmosFreeTier=${COSMOS_FREE:-true} -o none && ok "deployed"
  az resource list -g $RG --query "[].{name:name, type:type}" -o table ;;
functions)
  say "Functions: publish + zip deploy"
  rm -rf /tmp/dm-fn && dotnet publish src/DocMind.Processing -c Release -o /tmp/dm-fn --nologo -v q
  (cd /tmp/dm-fn && rm -f ../dm-fn.zip && zip -qr ../dm-fn.zip .)
  az functionapp deployment source config-zip -g $RG -n $FN --src /tmp/dm-fn.zip -o none && ok "deployed to $FN"
  az functionapp function list -g $RG -n $FN --query "[].name" -o tsv | sed 's#.*/#  • #' ;;
samples)
  say "Loading the sample documents (Hoysala Cycleworks, an invented company)"
  curl -s -X POST "$(out webUrl)/api/samples"; echo ;;
evals)
  say "Golden questions against $(out webUrl)"
  dotnet run --project src/DocMind.Evals -- --url "$(out webUrl)" ;;
status)
  say "DocMind"
  echo "  App: $(out webUrl)"
  say "Library"
  curl -s "$(out webUrl)/api/documents" | python3 -c "import json,sys
for d in json.load(sys.stdin): print(f\"  {d['fileName']:<28} {d['status']:<9} {d['chunks']:>3} chunks  {d.get('warning') or d.get('error') or ''}\")" ;;
delete)
  say "Deleting $RG and everything in it"
  az group delete -n $RG --yes && ok "gone"
  # AI accounts are soft-deleted for 48 hours, and a soft-deleted free (F0) account still counts as
  # "your one free account". Purge them so you can deploy again straight away.
  for a in $(az cognitiveservices account list-deleted --query "[?contains(name,'$SUF')].[name,location] | [].join(',', @)" -o tsv); do
    n=${a%,*}; l=${a#*,}
    az cognitiveservices account purge -n $n -g $RG -l "$l" -o none && ok "purged soft-deleted $n"
  done
  rm -f .live.env ;;
*) sed -n '2,10p' "$0" ;;
esac
