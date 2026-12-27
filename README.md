# Governed Autonomous Procurement System

An educational portfolio project: an AI procurement assistant whose recommendations are checked by deterministic governance rules before they are shown.

**Status: a prototype for local development. It is not ready for production.** There is no order approval workflow and no order execution, so nothing is bought or submitted. All suppliers, products and budgets are fictional.

## What it does

- Chat assistant and catalogue browser (React, TypeScript, Vite).
- ASP.NET Core Web API on .NET 10 with EF Core and SQLite.
- Assistant built with Microsoft Agent Framework and OpenAI. It only proposes; it cannot approve.
- Governance rules with [`SuperSemantics.Vsl`](https://www.nuget.org/packages/SuperSemantics.Vsl) 0.2.0: supplier status, product relevance, budget and stock are checked, and the check fails closed.
- Sign-in with four roles (Administrator, Requester, Approver, Auditor) and cost-centre scopes, checked by the server.
- An optional audit ledger with verification tools (off by default).

## You need

- .NET SDK **10.0.404** (pinned in `global.json`)
- Node.js 20.19 or later, or 22.12 or later
- An OpenAI API key for the assistant. The build and the tests work without one.

## Run it (Windows PowerShell)

Build and test:

```powershell
cd backend
dotnet restore Procurement.slnx
dotnet build Procurement.slnx --no-restore
dotnet test Procurement.slnx --no-build
```

Create the first accounts, then type a password for each one you want to use. There are no default passwords. A password has at least 12 characters with upper and lower case letters, a digit and a symbol.

```powershell
dotnet run --project src\Procurement.IdentityAdmin -- init-accounts
dotnet run --project src\Procurement.IdentityAdmin -- set-password --email requester@gmail.com
dotnet run --project src\Procurement.IdentityAdmin -- grant-scope --email requester@gmail.com --department Manufacturing --cost-centre MFG-001
```

`init-accounts` creates the local sign-in names `administrator@`, `requester@`, `approver@` and `auditor@gmail.com`. No mail is sent to them. `--help` lists all commands, including `create-account` for your own addresses.

Start the API. Set the key in the terminal only; never put it in a file in this repository.

```powershell
$env:OPENAI_API_KEY = "<your key>"
dotnet run --project src\Procurement.Api --urls http://localhost:5000
```

Start the frontend in a second terminal, then open `http://localhost:5173`:

```powershell
cd frontend
npm ci
npm run dev
```

## Demonstration database

You do not need any database file. When the API first starts, it creates `backend\data\procurement.db` from the migrations and fills it with fictional suppliers, products, budgets and stock reservations. Starting it again adds only what is missing. To start over, stop the API and delete that file.

Accounts are kept separately in `backend\data\identity.db`. Neither file belongs in Git.

## Security notes

- Sign-in uses an email address and a password only. There is no second factor.
- Run it on your own computer. **Do not expose the API to a public or untrusted network.**
- For production it would need at least a second factor, HTTPS with security headers, protected key and data storage, monitoring and an independent security assessment. No penetration test or external assessment has been done.

## Layout

```
backend/
  Procurement.slnx       the solution
  governance/            governance rules
  src/                   API, domain, database, sign-in, audit ledger and operator tools
  tests/                 backend tests
  deployment/            example production settings (placeholders only)
frontend/                web interface and its tests
```
