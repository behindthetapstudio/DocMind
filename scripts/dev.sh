#!/bin/bash
# Run DocMind on your laptop. Needs only the .NET 10 SDK: no Docker, no Azure account.
#   ./scripts/dev.sh                     offline: hashed vectors, answers quoted from your documents
#   OLLAMA=1 ./scripts/dev.sh            a real local model through Ollama (ollama pull llama3.2; ollama pull nomic-embed-text)
# Then open http://localhost:5500, go to Library and press "Load sample documents".
set -euo pipefail
cd "$(dirname "$0")/.."
if [ -n "${OLLAMA:-}" ]; then export Ollama__Endpoint=http://localhost:11434; fi
echo "DocMind: http://localhost:5500"
exec dotnet run --project src/DocMind.Web --launch-profile http
