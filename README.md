# Governed Autonomous Procurement System

An AI-assisted procurement system in which an assistant recommends, fixed rules check, and a person decides.

A Requester describes a need in plain language. The assistant finds a suitable product in the catalogue. The backend then runs six governance checks, and only an authorised human Approver can approve the order. Every order step is recorded as evidence.

> **Status: a prototype for local development and demonstration. It is not ready for production.**
> Order execution is a **simulation**: no supplier is contacted, nothing is bought and no money moves. All suppliers, products and budgets are fictional.

## Contents

[Objectives](#project-objectives) ·
[Capabilities](#key-capabilities) ·
[Architecture](#architecture) ·
[Workflow](#procurement-workflow) ·
[Governance](#governance-architecture) ·
[Technology](#technology-stack) ·
[Structure](#repository-structure) ·
[Prerequisites](#prerequisites) ·
[Setup](#installation-and-setup) ·
[Running](#running-the-application) ·
[Testing](#testing) ·
[Security](#security-and-governance-considerations) ·
[Limitations](#known-limitations) ·
[Future work](#future-enhancements) ·
[Status](#project-status)

## Project objectives

| Problem | How this project addresses it |
| --- | --- |
| Requests arrive as free text | The assistant turns a message into a structured request, and asks when something is missing |
| Products and suppliers must be suitable | The backend checks price, quantity, relevance and supplier status against the catalogue |
| Spending must fit budget and stock | Budget and stock evidence is read from the database, never from the AI model |
| AI output cannot be trusted by itself | Six deterministic governance checks run on every recommendation, and again on the order |
| Responsibility must stay with people | Only a human Approver, within a cost centre and a limit, can approve an order |
| Decisions must be explainable later | Decisions are registered, approvals are signed, and order steps go into a hash-chained ledger |

## Key capabilities

These are implemented:

- **Procurement assistant.** A chat for Requesters. It handles purchase requests, clarifying questions and follow-up questions about earlier recommendations. Conversations are saved per person. Deleting them removes the chat only, never orders or evidence.
- **Procurement catalogue.** Products, categories and suppliers for three sample industries: general procurement, automotive and logistics, and healthcare.
- **Supplier validation.** Only suppliers with the status Approved can be recommended or ordered from.
- **Budget validation.** Allocation and commitments of a cost centre, with a small part that must stay free.
- **Stock validation.** Available stock after existing reservations.
- **Governance checks.** Six required checks, built with [`SuperSemantics.Vsl`](https://www.nuget.org/packages/SuperSemantics.Vsl). Missing or unreliable evidence counts as a failed check.
- **Orders.** A Requester submits a recommendation as an order. One recommendation can become one order only.
- **Human approval.** An Approver approves or rejects within their cost centres and limit, and never their own order.
- **A new check after the approval.** An approval does not replace governance. When the Requester starts the execution, all six checks run again. If one fails, the order is stopped as **Denied by governance**. The approval stays on record but no longer counts.
- **Simulated execution.** It starts only after that check has passed.
- **Role-based access.** Four roles, checked by the server for every request.
- **Audit evidence.** A hash-chained ledger written with VerbaLedger, with a signed checkpoint. It holds the steps of every order, and what governance decided about every recommendation, also when it was blocked and no order exists. The Auditor has views for ledger events, security events and a compliance report.
- **Optional second audit ledger for recommendations**, with independent verification tools. It is off by default.

What does not exist yet is listed under [Future enhancements](#future-enhancements).

## Architecture

```mermaid
flowchart TB
    user["Requester, Approver, Auditor, Administrator"]
    web["Web interface<br/>React, TypeScript, Vite"]
    openai["OpenAI API"]

    subgraph api["ASP.NET Core API, one process"]
        auth["Sign-in, roles and scopes"]
        agent["Procurement assistant<br/>Microsoft Agent Framework"]
        catalogue["Catalogue"]
        orders["Order workflow<br/>submit, human decision, simulated execution"]
        gov["Governance gate<br/>six checks with SuperSemantics.Vsl"]
    end

    subgraph store["Local storage"]
        idb[("Accounts<br/>identity.db")]
        pdb[("Catalogue, budgets, stock,<br/>chats and orders<br/>procurement.db")]
        adb[("Decision register<br/>governance-audit.db")]
        ledger[("Order evidence ledger<br/>VerbaLedger file, signed checkpoint")]
    end

    user --> web
    web -->|"/api"| auth
    auth --> agent
    auth --> catalogue
    auth --> orders
    auth --> idb
    agent <-->|"request text, candidates"| openai
    agent -->|"read-only tools"| catalogue
    agent -->|"validated proposal"| gov
    orders -->|"order content"| gov
    catalogue --> pdb
    orders --> pdb
    gov -->|"reads evidence"| pdb
    gov -->|"records decision"| adb
    orders -->|"records each step"| ledger
```

| Layer | Responsibility | Where |
| --- | --- | --- |
| Web interface | Pages for each role. It hides what a role cannot use, but it is not the protection | `frontend/` |
| API | Endpoints, sign-in, assistant workflow, order workflow, wording for each role | `backend/src/Procurement.Api` |
| Domain | Entities, statuses and audit contracts | `backend/src/Procurement.Core` |
| Governance | The six policies, the specification and its evaluation. No database, no AI | `backend/governance/Procurement.Governance` |
| Infrastructure | EF Core databases, migrations, sample data, budget, stock and supplier evidence | `backend/src/Procurement.Infrastructure` |
| Identity | Accounts, passwords, sessions, roles, scopes, security events | `backend/src/Procurement.Identity` |
| Evidence | Writing the ledgers, checking them, incidents, backup and restore | `Procurement.AuditLedgerWriter`, `AuditLedger.*`, `Procurement.Incidents`, `Procurement.AuditOps` |

The model understands messages and ranks products that the backend has already validated. It has read-only catalogue tools and no access to the database, the governance rules or the order workflow.

## Procurement workflow

```mermaid
flowchart TD
    A["Requester describes a need"] --> B["Assistant interprets the request"]
    B --> C{{"Is something missing?"}}
    C -->|"Yes"| D["Assistant asks a question"]
    D --> A
    C -->|"No"| E["Catalogue products and suppliers are retrieved"]
    E --> F{{"Backend validation:<br/>price, quantity, relevance, supplier"}}
    F -->|"Nothing suitable"| X["Stop: reason and next steps are shown"]
    F -->|"Valid"| G{{"Six governance checks<br/>on the recommendation"}}
    G -->|"Any check fails"| X
    G -->|"All pass"| H["Requester submits the order"]
    H --> I{{"Six governance checks<br/>on the order"}}
    I -->|"Any check fails"| Y["Order is stopped"]
    I -->|"All pass"| J["Order waits for approval"]
    J --> K{{"Human Approver decides"}}
    K -->|"Reject"| Z["Order is rejected"]
    K -->|"Approve"| L{{"Checks run again"}}
    L -->|"Any check fails"| Y
    L -->|"All pass"| M["Approval is signed and recorded"]
    M --> N["Requester starts the simulated execution"]
    N --> O{{"Checks run again and the<br/>approval signature is verified"}}
    O -->|"Any check fails"| Y
    O -->|"All pass"| P["Simulated execution is recorded"]
```

- **An order reaches an Approver only when all six checks have passed.** Passing them is not an approval.
- If a check cannot be completed, for example because evidence cannot be read or recorded, the order does not move forward.
- **An approval never overrides a failed check.** The check before the execution and the authorisation are one database transaction, so a supplier, price, stock level or budget in the database cannot change between the two.
- An order that was denied after its approval is closed. Going on needs a new recommendation, with its own checks and its own approval.
- A Requester can cancel an order until its execution starts.

What the similar-sounding results mean:

| Result | Who or what decided | Is there an order? |
| --- | --- | --- |
| Recommendation blocked | Backend rules and governance, before an order | **No.** The Auditor finds it in the ledger events |
| Denied by governance | Governance: at submission, at approval or after the approval | Yes |
| Rejected | A human Approver, with a reason | Yes |
| Execution failed | A technical failure of the simulation. It can be tried again, with new checks | Yes |

## Governance architecture

Five steps that are often mixed up are separate here:

| Step | Who | What it means | What it does not mean |
| --- | --- | --- | --- |
| Recommendation | AI assistant | "This product fits the request" | Not checked by governance, not ordered |
| Governance validation | Fixed rules in code | Six checks with evidence from the database | Not a judgement by the AI |
| Governance clearance | Fixed rules in code | "The rules have no objection" | **Not an approval** |
| Human approval | Authorised Approver | A person takes the decision | Not possible without clearance |
| Execution | Requester, after approval | A simulated purchase | Not a real purchase |

```mermaid
flowchart TB
    subgraph ai["AI: may only recommend"]
        R["Assistant recommends a product"]
    end
    subgraph rules["Fixed rules: may only clear or refuse"]
        V["Six governance checks"]
        C["Governance clearance"]
    end
    subgraph people["People: decide"]
        S["Requester submits the order"]
        H["Approver approves or rejects"]
    end
    subgraph sim["Simulation: only after human approval"]
        E["Simulated execution"]
    end

    R --> V
    V -->|"all six pass"| C
    V -->|"any fails"| N["Not cleared"]
    C --> S
    S -->|"checks run again"| H
    H -->|"approves, checks run again"| E
    H -->|"rejects"| N2["Rejected"]
```

The six required checks:

| Code | Check | Question |
| --- | --- | --- |
| INV-01 | Supplier eligibility | Is the supplier approved, according to independent evidence? |
| INV-02 | Product relevance | Does the product match the original request? |
| INV-03 | Proposal integrity | Is the proposal unchanged, and not already ordered? |
| INV-04 | Data validity | Is all evidence complete, consistent and recent enough? |
| PRE-01 | Budget headroom | Does the remaining budget cover the purchase, with some room left? |
| PRE-02 | Stock headroom | Does the available stock cover the quantity, with some room left? |

**How VSL is used.** The checks are declared as a specification with `SuperSemantics.Vsl`: four invariants and two pre-conditions. When the application first needs the specification, it is verified and activated; if that fails, nothing is cleared. The gates run through the Microsoft Agent Framework adapter of the same SDK. The policies behind them are ordinary, testable C# code.

**How VerbaLedger is used.** VerbaLedger is the ledger of the same SDK. Each entry contains the hash of the one before it. This project adds a signed checkpoint and checks the chain before it writes and before an order is approved or executed.

**What is recorded for a recommendation.** The request, the start and the result of the governance check, and whether the recommendation was cleared or blocked, with the rule that stopped it (for example `INV-01`). These entries have a reference that begins with `REQ-`, because a request is not an order. They hold ids and codes, not the words of the request. If they cannot be written, the recommendation is shown but cannot be submitted.

## Technology stack

| Area | Technology |
| --- | --- |
| Backend | .NET 10 (SDK 10.0.404), ASP.NET Core Web API, C# |
| Frontend | React 19.3, TypeScript 7.0, Vite 8.4, Lucide icons |
| Database | SQLite with Entity Framework Core 10.0.16 |
| AI integration | Microsoft Agent Framework 1.28.0, Microsoft.Extensions.AI.OpenAI 10.11.0, model `gpt-5.4-mini` (configurable) |
| Governance and evidence | SuperSemantics.Vsl 0.2.0 and SuperSemantics.Vsl.AgentFramework 0.2.0 |
| Sign-in | ASP.NET Core Identity 10.0.16 |
| Testing | xUnit 2.9.3, ASP.NET Core test host, Vitest 5.1, Testing Library |

## Repository structure

```
├── backend/
│   ├── Procurement.slnx            the solution
│   ├── governance/                 governance policies and specification
│   ├── src/
│   │   ├── Procurement.Api/            web API, assistant and order workflow
│   │   ├── Procurement.Core/           domain model
│   │   ├── Procurement.Infrastructure/ databases, migrations, sample data, evidence
│   │   ├── Procurement.Identity/       accounts, sessions, roles, scopes
│   │   ├── Procurement.IdentityAdmin/  command-line tool for accounts
│   │   ├── Procurement.AuditLedgerWriter/  writes the evidence ledgers
│   │   ├── Procurement.Incidents/      record of audit incidents
│   │   ├── Procurement.AuditOps/       operator tool, backup and restore
│   │   └── AuditLedger.*/              ledger format, signing, verifier, custodian
│   ├── tests/                      four test projects
│   ├── deployment/                 example production settings, placeholders only
│   ├── samples/                    small VSL learning example, not part of the solution
│   ├── tools/                      VerbaLedger compatibility check, not part of the solution
│   └── data/                       local databases and evidence, never in Git
├── frontend/
│   └── src/
│       ├── api/                    requests to the backend
│       ├── auth/                   session, and pages for each role
│       ├── chat/                   conversation state
│       ├── components/             pages and parts, grouped by feature
│       ├── hooks/, utils/, config/ shared helpers
│       ├── styles/                 design tokens and styles
│       └── test/                   frontend tests
└── global.json                     pins the .NET SDK
```

The [VSL example](backend/samples/VslGovernanceDemo/README.md) and the [compatibility check](backend/tools/VerbaLedgerCompatibility/README.md) have their own README.

## Prerequisites

| Tool | Version | Note |
| --- | --- | --- |
| .NET SDK | exactly **10.0.404** | `global.json` accepts no other version |
| Node.js | **22.22.2** or later in version 22, **24.15** or later in version 24, or **26** and later | Needed by the frontend test tools. Last used on Windows: 26.13.1 |
| npm | the one that comes with Node.js | |
| Database server | none | SQLite files are created on first start |
| OpenAI API key | for the assistant only | Build, tests, sign-in, catalogue and existing orders work without one |

The commands below are for Windows PowerShell. Development and use are on Windows; the tests also run on Linux.

## Installation and setup

**1. Clone the repository**

```powershell
git clone https://github.com/raheshcse/Governed-Autonomous-Procurement-System.git
cd Governed-Autonomous-Procurement-System
```

**2. Restore and build the backend**

```powershell
cd backend
dotnet restore Procurement.slnx
dotnet build Procurement.slnx --no-restore
```

**3. Create the first accounts** (in `backend`)

There are no default passwords. You type each one at a prompt. It needs at least 12 characters with upper and lower case letters, a digit and a symbol.

```powershell
dotnet run --project src\Procurement.IdentityAdmin -- init-accounts

dotnet run --project src\Procurement.IdentityAdmin -- set-password --email requester@gmail.com
dotnet run --project src\Procurement.IdentityAdmin -- grant-scope --email requester@gmail.com --department Manufacturing --cost-centre MFG-001

dotnet run --project src\Procurement.IdentityAdmin -- set-password --email approver@gmail.com
dotnet run --project src\Procurement.IdentityAdmin -- grant-scope --email approver@gmail.com --department Manufacturing --cost-centre MFG-001 --limit-nzd 5000

dotnet run --project src\Procurement.IdentityAdmin -- set-password --email auditor@gmail.com
dotnet run --project src\Procurement.IdentityAdmin -- grant-scope --email auditor@gmail.com --department Manufacturing --cost-centre MFG-001

dotnet run --project src\Procurement.IdentityAdmin -- set-password --email administrator@gmail.com
```

These are local sign-in names only; no mail is ever sent to them. `--help` lists all commands, including `create-account` for your own addresses.

**4. Store your OpenAI key** (in `backend`)

.NET User Secrets keeps the key in your Windows profile, outside the repository. **Never put it in a file in this repository, and never commit it.**

```powershell
dotnet user-secrets set "ProcurementAgent:ApiKey" "<your key>" --project src\Procurement.Api
```

The first of these that has a value is used:

1. The User Secret `ProcurementAgent:ApiKey`, in Development only.
2. The setting `ProcurementAgent:ApiKey`, normally the environment variable `ProcurementAgent__ApiKey`.
3. The environment variable `OPENAI_API_KEY`.

**5. Install the frontend packages**

```powershell
cd ..\frontend
npm ci
```

**The database needs no setup.** On its first start the API creates its databases in `backend\data`, applies the migrations and adds fictional suppliers, products, budgets and stock. Starting it again adds only what is missing.

<details>
<summary>Local files, starting over and backups</summary>

| Path in `backend\data` | Content |
| --- | --- |
| `procurement.db` | Catalogue, budgets, stock, conversations, orders |
| `identity.db` | Accounts, sessions, security events |
| `governance-audit.db` | Register of governance decisions |
| `procurement.order-evidence` | The order evidence ledger |
| `procurement.order-checkpoint` | Its signed checkpoint |
| `procurement.order-keys` | The signing key (encrypted) and public keys |

`procurement.db` and the three order folders belong together. To start over, stop the API and delete all four, not only the database. To copy or back up, copy all of them while the API is stopped, together with the Data Protection key folder (`Identity:KeyFolder`).

</details>

## Running the application

Start the API in one terminal:

```powershell
cd backend
dotnet run --project src\Procurement.Api
```

Start the web interface in a second terminal, then open <http://localhost:5173>:

```powershell
cd frontend
npm run dev
```

| Part | Address |
| --- | --- |
| Web interface | `http://localhost:5173` |
| API | `http://localhost:5000` |
| Health checks | `http://localhost:5000/health/live` and `/health/ready` |

- **Proxy.** The browser talks only to the web address. The Vite development server forwards `/api` to the API, so no CORS setup is needed. To use another API address, copy `frontend/.env.example` to `frontend/.env.local` and set `VITE_DEV_PROXY_TARGET`.
- **Environment.** `dotnet run` uses the launch profile: Development, port 5000. With `--no-launch-profile`, or when the built program is started directly, the environment is Production and the User Secret is not read.
- **Key problems.** Without a key, the assistant says that it is not configured and the rest works. If OpenAI refuses the key, the log says `authentication_failed`. The key itself is never logged.

## Testing

```powershell
cd backend
dotnet build Procurement.slnx
dotnet test Procurement.slnx --no-build

cd ..\frontend
npm run typecheck
npm test
npm run build
```

Stop the API first, because a running API locks files that the build has to replace. The tests need no OpenAI key and use temporary databases.

| Project | Covers |
| --- | --- |
| `Procurement.Governance.Tests` | The six policies and the specification |
| `Procurement.Infrastructure.Tests` | Databases, evidence providers, decision register |
| `Procurement.Api.Tests` | Assistant, orders, sign-in, roles, visibility for each role |
| `Procurement.AuditTrail.Tests` | Ledgers, verifier, incidents, backup, operations |
| `frontend/src/test` | Pages, session handling, API client |

**Latest recorded results (2 January 2027)**

| System | Backend | Frontend |
| --- | --- | --- |
| Windows, full run | 2,044 of 2,044 passed; build without warnings | 128 of 128 passed; typecheck and build passed |
| Linux, full run | 2,044 of 2,044 passed | 128 of 128 passed; typecheck and build passed |

## Security and governance considerations

| Topic | What is implemented |
| --- | --- |
| Credentials | The OpenAI key comes from User Secrets or the environment only. Passwords are stored as salted PBKDF2 hashes. There are no default passwords |
| Sessions | HTTP-only, same-site cookies, a CSRF token for every changing request, account lockout and request limits |
| Authorisation | Checked by the server for role, department, cost centre and approval limit. An endpoint without a rule of its own still requires a complete sign-in |
| Human approval | Required for every order. The assistant has no account and no way to approve or execute |
| Governance | Fails closed: unknown is never treated as passed |
| Evidence | Approvals are signed by the server and bound to the exact order content. The order ledger is hash-chained, with a signed checkpoint |
| Separation | Requester, Approver, Auditor and Administrator see different information. Nobody can approve their own order |

What this does **not** give you:

- **The evidence is not tamper-proof.** It shows many kinds of changes, but somebody who controls the server account and its keys could still forge records.
- An approval signature is made by the server, not personally by the Approver.
- No penetration test or external security assessment has been done.
- **Run it on your own computer only. Do not expose the API to a public or untrusted network.**

The chat text and the candidate products are sent to OpenAI. For follow-up questions, so are the recorded facts of earlier recommendations: the outcome, its reasons and the status of the order. Account names and passwords are not. Use fictional data only.

## Known limitations

- **High load.** Under extreme load on Linux (50 requests at once, slowed disk, busy processor), a few requests failed with HTTP 500 because the SQLite database was locked. This was not seen on Windows and is **not resolved**.
- **One API process only.** Order decisions and ledger writing take turns inside one process. SQLite allows one writer at a time.
- **Sign-in uses a password only.** There is no second factor.
- **No HTTPS or hosting setup** is included.
- **Budget figures for Requesters.** They see whether a purchase fits the budget. Amounts are shown only when the budget stops the request.
- **No procurement policy texts.** The assistant cannot answer questions about organisational policy.
- **Three of seven industries** have sample data. The others are listed without products.
- **The optional audit ledger for recommendations** (a second, more detailed one) is off by default, has a size limit, and its checks must be started by a person.
- **Evidence for recommendations begins with the version that introduced it.** Requests from before that are not in the ledger, and they are not added afterwards.
- **The check after the approval runs when the Requester starts the execution**, not earlier. Until then an approved order is shown as Approved, also when its supplier has been suspended in the meantime.
- **Stock is not reserved** by an approval or by the simulated execution. Two approved orders can rely on the same stock.
- **A server that stops in the middle of a governance check** leaves a "started" event without a result. Nothing was recommended or executed then, but no event says so.

## Future enhancements

None of these exist today:

- Budget figures for a Requester's own cost centre, supplied by the backend
- Approved, versioned policy texts that the assistant can quote
- A second factor for sign-in
- HTTPS hosting with protected storage for keys and data
- A database that supports several API processes
- Automated build and test runs for every change
- Rotation and retention rules for the ledgers

## Project status

An educational portfolio project. The workflow from request to simulated execution is implemented and covered by automated tests. It has not been deployed, and it is not ready for production. No licence has been chosen yet.
