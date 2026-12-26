# DocMind

Ask questions about your own documents and get answers with sources. Upload PDFs, Word files, text or photos of
pages; DocMind reads them, removes personal data, splits them into chunks, indexes them for **hybrid search** in
**Azure AI Search**, and answers with **Azure OpenAI** (gpt-4.1-mini), citing the page every fact came from.
.NET 10 on Azure, free tiers wherever they exist.

Project 5 of the free .NET on Azure course on the Behind the Tap YouTube channel (after CloudStart, ShopSwift,
StreamForge and CityPulse). The sample documents belong to **Hoysala Cycleworks, an invented company**: every name,
number and ID in them is made up.

```
 Upload ──▶ Blob Storage ──▶ queue ──▶ Functions: IngestDocument
 (web app)                              │ 1. read      PdfPig · Document Intelligence (scans, photos)
                                        │ 2. chunk     by heading, ~400 tokens, with overlap
                                        │ 3. redact    Azure AI Language (PII)
                                        │ 4. shield    Content Safety Prompt Shields (injected instructions)
                                        │ 5. embed     text-embedding-3-small (512 dimensions)
                                        └ 6. index ──▶ Azure AI Search (keywords + vectors)

 Question ──▶ Prompt Shields ──▶ rewrite follow-ups ──▶ hybrid search ──▶ gpt-4.1-mini ──▶ streamed answer + [1][2] citations
                                                                         (only from the sources)
 Cosmos DB: documents, conversations (30-day TTL), daily token usage and the budget
```

## Run it on your laptop

Only the .NET 10 SDK is needed. Every Azure service has a local stand-in: SQLite instead of Cosmos DB and AI Search
(FTS5 keywords + in-memory vectors), a folder instead of Blob Storage, an in-memory queue instead of Functions,
regular expressions instead of the PII model, a phrase list instead of Prompt Shields. Without a model, answers
quote the best-matching sentences.

```bash
./scripts/dev.sh                 # http://localhost:5500 → Library → "Load sample documents"
OLLAMA=1 ./scripts/dev.sh        # a real local model: ollama pull llama3.2 && ollama pull nomic-embed-text
dotnet test tests/DocMind.Tests  # unit tests, including the full RAG flow with a fake model
dotnet run --project src/DocMind.Evals   # the golden questions: retrieval, grounding, correctness
```

## Run it on Azure (Episode 17)

In Azure Cloud Shell:

```bash
git clone https://github.com/behindthetapstudio/DocMind && cd DocMind
./scripts/azure-live.sh quota       # which regions give your subscription the two models
OAI_LOC=eastus ./scripts/azure-live.sh deploy
./scripts/azure-live.sh functions
./scripts/azure-live.sh samples
./scripts/azure-live.sh evals
./scripts/azure-live.sh delete      # when you're done: removes everything and purges the AI accounts
```

| Service | Tier | Free allowance |
|---|---|---|
| Azure OpenAI | Standard (pay per token) | none: gpt-4.1-mini is a few paise per question |
| Azure AI Search | Free | 50 MB, 3 indexes, vector + hybrid search |
| Document Intelligence | F0 | 500 pages a month (first 2 pages of each document) |
| Azure AI Language | F0 | 5,000 text records a month |
| Content Safety | F0 | 5,000 calls a month |
| Cosmos DB | free tier | 1000 RU/s, 25 GB |
| Functions | Flex Consumption | monthly free grant |
| Container Apps | Consumption | monthly free grant |
| Storage (blobs, queues) | Standard LRS | pennies |

No keys anywhere: one managed identity, and a role per service (see `infra/main.bicep`).

## Episodes

1. DocMind: ask your own documents · 2. Upload and store · 3. Getting text out of files ·
4. Chunking that keeps meaning · 5. Embeddings · 6. Hybrid search with Azure AI Search ·
7. The ingestion pipeline: queues and Functions · 8. Grounded answers with citations · 9. Streaming answers ·
10. Follow-up questions and memory · 11. Personal data: PII redaction · 12. Prompt injection and Prompt Shields ·
13. Evals: measuring answer quality · 14. Hosting without keys · 15. Tokens, rate limits and cost ·
16. Monitoring an AI app · 17. The full run on Azure, then delete everything
