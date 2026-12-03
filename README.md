# Governed Autonomous Procurement System

A **multi-industry**, chatbot-driven **autonomous procurement agent with runtime governance**. This is an educational portfolio project. All suppliers, organisations, brands and products in it are fictional.

Project root: `C:\Rahesh\AI Agents\Governed Autonomous Procurement System`
(Earlier name: *AI Procurement and Order Governance Platform*.)

## The idea in one minute

- A user types a procurement goal into a **chatbot** (for example "I need ten laptops and monitors for the new team").
- An **autonomous agent** behind the chatbot plans the work, calls tools (catalogue search, stock checks, preparing an order), looks at the results, and keeps going until the goal is met.
- The **backend** is the only thing that touches the database. It runs fixed, deterministic validation rules.
- **VSL (VSL-Core.NET)** governs the *protected actions*, such as submitting or executing an order. The backend must call VSL explicitly at those points. VSL does not intercept anything by itself.
- Some orders need a **human approval** (by value, using a simulated approver hierarchy). Orders are only ever **simulated**; no real purchase is made.
- Everything important is written to an **audit trail**.

The chatbot is the user interface. The agent does the work behind it. VSL governs protected actions.

Rules that stay true for the whole project:

- The AI agent never reads or writes the database directly, never approves, and never executes. It can only call permitted backend tools.
- The role switcher planned for approvals is a demo simulator, **not** authentication.
- The catalogue is generic and configurable. The platform is not specific to any one industry.

## Industries

The platform is multi-industry. The initial demo data focuses on two industries, with generic data kept for the rest.

| Industry option (planned dropdown) | Sample data today |
|---|---|
| General Procurement | Yes: office, IT, safety, cleaning, tools and hardware |
| Automotive & Logistics | **Rich demo dataset**: vehicle parts, service fluids and lubricants, workshop consumables, workshop tools and equipment, fleet and logistics supplies |
| Healthcare | **Rich demo dataset**: medical consumables, personal protective equipment, infection control and cleaning, medical equipment and accessories, healthcare facility supplies |
| Manufacturing, Construction, Hospitality, IT & Corporate | Not yet configured (no demo data) |

How industries are represented: each industry is a list of category names in code (`SampleIndustries` in `Procurement.Infrastructure/Seeding`). Every category belongs to exactly one industry. This needed **no schema change and no migration**. Industry-specific details live in each category's configured attribute definitions (for example `sterile` and `single_use` for medical consumables, `fluid_type` for service fluids). An optional `reorder_level` attribute lets the demo show replenishment: out of stock, below reorder level, and healthy stock.

The industry dropdown itself is **not built**. It belongs to the Chat Interface phase. It is expected to read this industry list (for example through a small read-only endpoint) and filter products by the categories of the chosen industry. Industries without data will show "not yet configured".

Sample data uses fictional suppliers only, with a mix of Approved, Pending, Suspended and Blocked compliance statuses. There are no real logos, proprietary data, or patient or personal information.

## What exists today

| Area | Status |
|---|---|
| Phase 2: domain model, EF Core + SQLite, initial migration, database tests | Complete. |
| Phase 3: read-only catalogue API and idempotent sample data, with tests | Complete. |
| Alignment update: automotive and healthcare sample datasets, industry list | Complete. |
| Phase 4: chat interface and catalogue browser (`frontend/`) | Built. TypeScript check, production build and 22 frontend tests passed in a scratch copy. Not yet run by you against the live backend. |
| Phase 5: procurement agent foundation (Microsoft Agent Framework) | **Complete.** Backend build succeeded; 139 backend tests passed, 0 failed, 0 skipped (no OpenAI key needed). Frontend: typecheck, 29 tests and build passed in a scratch copy. |
| VSL governance, human approvals, simulated execution, audit | **Not started** (later phases). |

### Phase 4 frontend (React + TypeScript + Vite)

An enterprise-style workspace: sidebar, industry dropdown (all seven options), a chat panel and a catalogue panel (products, suppliers, search and filters, product details). The chat is a **catalogue-only demonstration**: it searches the loaded catalogue and labels every reply as such. There is no agent, LLM, governance, approval or ordering behind it, and it never claims otherwise. The conversation lives in browser memory for the session only. The industry list is a frontend copy of `SampleIndustries.cs`; no backend change was made.

**API address.** All API calls go through `frontend/src/api/client.ts`, which reads the base URL from `src/config/app.ts`. By default requests go to `/api/...` on the same origin, and the Vite dev and preview servers forward `/api` to `http://localhost:5187`, so no CORS setup is needed. To change it, copy `frontend/.env.example` to `frontend/.env.local` and set `VITE_DEV_PROXY_TARGET` (where the dev server forwards) or `VITE_API_BASE_URL` (a direct absolute URL; the API would then need CORS, which it does not have yet).

```powershell
# terminal 1: backend
dotnet run --project backend\src\Procurement.Api --urls http://localhost:5187

# terminal 2: frontend
Set-Location frontend
npm install
npm run dev          # http://localhost:5173
npm run typecheck
npm test
npm run build
```

### Phase 5: procurement agent foundation (Microsoft Agent Framework)

`POST /api/procurement/runs` with `{ "message": "...", "industryCode": "healthcare", "conversationId": "optional" }` runs a
deterministic workflow built with Microsoft Agent Framework for .NET (packages `Microsoft.Agents.AI` and
`Microsoft.Agents.AI.Workflows` 1.28.0, `Microsoft.Extensions.AI.OpenAI` 10.11.0). One agent reasons inside designated steps:
intake, normalise, clarify (can stop and ask), bounded plan, catalogue search (read-only tools), evaluate, select, finalise.
The backend, not the model, decides supplier eligibility and calculates totals. The result is a **recommendation only**:
no purchase order is created or submitted, and there is no governance or approval yet (later phases).

The agent can reach the catalogue only through six read-only tools (`CatalogueToolbox`), which use the same `ICatalogueQueries`
as the public API. It has no database, SQL, file or HTTP access, and a test scans the agent code to keep it that way.

Set the OpenAI key outside the repository (never in `appsettings.json`):

```powershell
dotnet user-secrets set "ProcurementAgent:ApiKey" "<your key>" --project backend\src\Procurement.Api
# or, for the current terminal only:
$env:OPENAI_API_KEY = "<your key>"
```

The model name is `ProcurementAgent:Model` in `appsettings.json` (change it to a model your key can use). Without a key the API
still starts and the endpoint returns a clear 503 message. The chat UI uses the agent by default; "Offline demo mode" is an
explicit, labelled local catalogue search that does not call the agent.

#### Phase 5 completion summary

- **Final result:** build succeeded; 139 passed, 0 failed, 0 skipped.
- **Output fix.** The final workflow step yields the finished run state as the workflow output. MAF only allows an executor to yield types it has declared, so every run that reached that step failed with "Cannot output object of type ProcurementRunState". `FinalizeStep` now declares `[YieldsOutput(typeof(ProcurementRunState))]`.
- **Exception logging.** A failed workflow still returns a generic, safe message to API callers, but the real cause is now kept as the inner exception and written to the server log (no keys, prompts or stack traces in responses). The controller logs only the failure kind and the type of the underlying error.
- **Test service registration.** The API tests register the scripted model and fake services with `ConfigureTestServices`, which runs after `Program.cs`, so the fakes always replace the real registrations. Production registration is unchanged.
- **Regression tests added.** One checks that `FinalizeStep` declares the output type it yields; one checks that an unexpected workflow error gives a safe message and keeps its cause internally. A `RunStatus` alias in the workflow tests resolves a name clash with MAF's own `RunStatus`.
- **Not in Phase 5:** no purchase orders, supplier or ERP execution, VSL, or human approval. The live OpenAI path has not been exercised by automated tests (they use a scripted model); try it with a key set through user secrets.

#### Phase 5 exit audit hardening

- **Quantity and budget are checked against the user's own words.** If the AI proposes a quantity or budget that is not in the message, the backend drops it, adds a warning, and the agent asks (`RequestGrounding`).
- **A clarification can only continue in the same industry.** The saved partial request is keyed by conversation and industry.
- **Provider failures are diagnosable without leaking anything.** The server log records the error type and HTTP status (for example 401 wrong key, 404 unknown model), never the exception text.
- **The AI explanation is labelled** in the UI; prices and totals come only from the backend.
- **Known limits:** the endpoint has no authentication or rate limiting (local use only); ambiguity beyond missing item or quantity is not detected; the live OpenAI path has not been run.

### Catalogue API (read-only)

| Route | Notes |
|---|---|
| `GET /api/suppliers`, `GET /api/suppliers/{id}` | Compliance status and product count |
| `GET /api/categories`, `GET /api/categories/{id}` | Includes attribute definitions |
| `GET /api/products`, `GET /api/products/{id}` | Optional filters: `categoryId`, `supplierId`, `isActive` |

A missing ID returns 404. Money is stored and returned as integer NZ cents.

### Sample data

On startup the API applies the migration and adds any missing sample rows (17 suppliers, 15 categories, 61 attribute definitions, 55 products). It looks each item up by its natural key (name or SKU) and only inserts what is missing, so repeated runs create no duplicates and existing data is never changed or deleted. Two settings control this, both default `true`: `Startup:ApplyMigrations` and `Startup:SeedSampleData`.

## Layout

```
backend/
  Procurement.slnx                solution (all backend projects)
  Directory.Build.props           shared build settings for backend projects
  .config/dotnet-tools.json       pins dotnet-ef 10.0.10 (matches EF Core 10.0.10)
  data/procurement.db             the SQLite database (not committed to Git)
  src/Procurement.Core            domain entities and enums (no dependencies)
  src/Procurement.Infrastructure  EF Core, SQLite, migrations, sample-data seeder
  src/Procurement.Api             ASP.NET Core Web API (.NET 10), agent, appsettings.json
  tests/Procurement.Infrastructure.Tests   database, constraint and seeder tests
  tests/Procurement.Api.Tests              catalogue endpoint, agent and API contract tests
frontend/                         React + TypeScript + Vite chat interface
```

The `Procurement.*` project and namespace names are deliberately kept short and unchanged; only the product name changed.

Dependency direction: Api -> Infrastructure -> Core.

## Commands (PowerShell)

Run the .NET commands from the `backend` folder: the tool manifest in `backend\.config` is only found from there.

```powershell
Set-Location "C:\Rahesh\AI Agents\Governed Autonomous Procurement System\backend"

dotnet tool restore
dotnet restore Procurement.slnx
dotnet build Procurement.slnx --no-restore
dotnet test Procurement.slnx --no-build

# check the model still matches the migration
dotnet ef migrations has-pending-model-changes --project src\Procurement.Infrastructure --startup-project src\Procurement.Api

# run the API (creates and seeds data\procurement.db if needed)
dotnet run --project src\Procurement.Api --urls http://localhost:5187
```

Tests use temporary databases in the temp folder and never touch `backend\data\procurement.db`.

## Known notes

- `SQLitePCLRaw.lib.e_sqlite3` is referenced directly at 2.1.14 to avoid the vulnerable 2.1.11 that EF Core's SQLite provider pulls in (CVE-2025-6965). Remove it once EF Core ships a fixed dependency.
- Warnings are not treated as errors yet.

## Planned work (not implemented, order to be decided)

1. (Done in Phase 4: chat interface and catalogue browser. Real agent-backed conversation is still to come.)
2. Autonomous agent orchestration (LLM, LangGraph).
3. Agent tools and multi-step task execution.
4. Deterministic procurement validation.
5. VSL governance at protected action boundaries (explicit calls from the backend).
6. Human approval and escalation.
7. Simulated order execution.
8. Audit trail, recovery and autonomous task state.

### Phase 5 relevance fix
Products are now checked against what was asked for (`ProductRelevance`) before price, supplier and stock checks, so an unrelated cheap product can never be recommended. See `docs/PHASE_5_FINAL_ENGINEERING_AUDIT.md`. Backend verification of this change is pending.
