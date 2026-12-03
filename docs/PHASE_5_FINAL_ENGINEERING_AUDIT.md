# Phase 5 Final Engineering Audit

Date: 2026-12-03. Decision: **PARTIAL** (see section 11).

## 1. Project identity
- Path inspected: `C:\Rahesh\AI Agents\Governed Autonomous Procurement System`.
- `backend/Procurement.slnx` (Core, Infrastructure, Api; tests in `backend/tests/`), `frontend/` (React, TypeScript, Vite), `README.md`.
- `docs/` did not exist before this report, so no existing documentation was touched.
- The separate `autonomous-procurement-approval-agent` project was not accessed.

## 2. Executive summary
**PARTIAL.** The critical defect (office chairs request returned a stapler) has a confirmed root cause and a fix with
regression tests. But the backend has not been built or tested since the fix, because the environment used for this audit
has no .NET SDK. The live retest of the original request has not been done either. A PASS needs both.

## 3. Requirement traceability

| Requirement | Source files (`backend/src/Procurement.Api/Agent/` unless stated) | Test evidence | Status |
|---|---|---|---|
| Intake, industry, normalisation | `ProcurementRunService.cs`, `Workflow/ProcurementExecutors.cs`, `Services/RequestNormalizer.cs`, `Services/RequestGrounding.cs` | `ProcurementWorkflowTests`, `ProcurementRunsApiTests`, `ProcurementUnitTests` | Passed in last user run (139); later changes unrun |
| Clarification and continuation | `MissingInformationDetector`, `ClarifyStep`, `ConversationContextStore` (industry-bound) | clarification tests | Same |
| MAF workflow, limits, retries | `Workflow/ProcurementWorkflowFactory.cs`, `MaxRetries`, `MaxWorkflowSteps`, `ModelTimeoutSeconds` | step-limit, retry, final-step yield tests | Same |
| Six read-only tools | `Tools/CatalogueToolbox.cs` (reads only `ICatalogueQueries`) | `CatalogueToolboxTests`, `AgentBoundaryTests` | Same |
| Product relevance (new) | `Services/ProductRelevance.cs`, `Services/ProposalValidator.cs`, `EvaluateStep` | `ProductRelevanceTests` (new) | **Written, not yet run** |
| Supplier eligibility, stock, budget, totals | `Services/ProposalValidator.cs` | validator and workflow tests | Passed in last user run |
| Structured proposal, no order | `Contracts/ProcurementContracts.cs` (`PurchaseOrderCreated` always false, `Notice`) | workflow and API tests | Same |
| API errors | `Controllers/ProcurementRunsController.cs`, `AddProblemDetails` | provider-failure, unconfigured, 500 tests | Same |
| Frontend | `frontend/src/chat/*`, `components/chat/RunResponseCard.tsx` | 29 frontend tests | **Verified (this audit)** |
| Industry support | `SampleIndustries` (general, automotive-logistics, healthcare have data) | no-data industry test | Same as above |
| No schema change or DB write | `ICatalogueQueries` (`AsNoTracking`), no new migration | source-scan test | Verified by inspection |

## 4. Architecture assessment
- MAF genuinely orchestrates: each step is an `Executor`; branches and bounded retries are conditional edges on `ProcurementRunState.Route`.
- The model only proposes: a request draft, a plan, search tool calls, and a ranking. It never calculates totals or decides eligibility.
- Candidates come only from what the tools returned. The backend validates every one, and (new) checks that it is the item asked for.
- Unchanged by this audit: Api → Infrastructure → Core, MAF, OpenAI as configurable provider, no VSL.

## 5. Backend verification
| Command | Result |
|---|---|
| `dotnet tool restore` / `restore` / `build` / `test` | **Not run in this audit**: no .NET SDK in the environment. Not reported as passed. |
| Last user-reported run (before the audit fixes) | Build succeeded; 139 passed, 0 failed, 0 skipped. |
| Changed since that run | grounding, industry-bound store, logging, relevance gate, new tests, one API test edited. All need a fresh run. |

Please run from `backend`: `dotnet tool restore`, `dotnet restore Procurement.slnx`, `dotnet build Procurement.slnx --no-restore`, `dotnet test Procurement.slnx`.
Expect about 139 + the new tests (about 18 new cases in `ProductRelevanceTests`, plus the earlier audit tests).

## 6. Frontend verification (run in a clean copy; the mounted `node_modules` is Windows-built)
- `npm run typecheck`: exit 0.
- `npm test`: exit 0, 29 passed (2 files).
- `npm run build`: exit 0.
- No frontend source changed in this round. Failed AI requests show an error, not demo results; offline mode is a separate, labelled toggle.

## 7. Live OpenAI integration
- Authentication: HTTP 200 (reported by the user; not re-run here). Key is in User Secrets `ProcurementAgent:ApiKey`; it was not read or printed.
- A live model-backed workflow completed and produced a structured proposal.
- It recommended "Heavy-duty stapler" (Pacific Office Supplies Ltd) for "Recommend 10 office chairs under NZD 3000."
- **Root cause.** The seeded catalogue has no office chair. The search tools return whatever the model lists (the search is lenient; it also matches supplier names and can list a whole category), and every product returned was added to `SeenProducts`.
  `EvaluateStep` then checked each one only for supplier status, active, stock and budget. The stapler passed all four. The model's ranking
  (or, if it failed, the "cheapest validated" fallback) chose among products that were never compared with the request.
  So the system had no notion of "is this the thing that was asked for". It was not a fake-AI fallback.
- **Fix.** A deterministic relevance check, described in section 9. Semantic matching is **not** declared correct until the live request is re-run.
- **Retest.** Not yet done. Expected result for the seeded data: status `NoEligibleCandidates`, no proposal, message saying no suitable match was found.

## 8. Security and autonomy review
- Agent code references only `ICatalogueQueries` (read-only). A source-scan test forbids DbContext, SQL, files, `HttpClient`, and ordering terms in the `Agent/` folder.
- Tools validate input, are scoped to the selected industry, are call-limited, and turn failures into safe results.
- No purchase-order, submit, supplier-send or stock-write path exists. The response always says no order was created.
- Keys: user secrets or environment only; cleared from options after use; never logged (errors log type and HTTP status, not message text).
- Not present (Phase 6+): authentication, rate limiting, VSL, human approval.

## 9. Defects and resolutions

| # | Severity | Defect | Root cause | Affected files | Fix | Regression tests | Verification |
|---|---|---|---|---|---|---|---|
| 1 | **Critical** | Irrelevant product recommended (stapler for chairs) | No relevance check between search results and the request; cheapest-fallback among unrelated products | `Services/ProductRelevance.cs` (new), `Services/ProposalValidator.cs`, `Tools/CatalogueToolbox.cs`, `Services/ProductSearch.cs`, `Workflow/ProcurementExecutors.cs` | Relevance is now a validation check (`relevance`). A failed check makes `PassedValidation` false, so the product is rejected, never ranked, and never the cheapest fallback. If nothing relevant is found, the run ends with "no suitable match". | `ProductRelevanceTests` (below) | **Not yet run** |
| 2 | Medium | Quantity or budget invented by the model | Rule was prompt-only | `Services/RequestGrounding.cs` | Number must appear in the user's message | grounding unit and workflow tests | Not yet run |
| 3 | Medium | Clarification continued in another industry | Store keyed by conversation only | `ConversationContextStore.cs` | Keyed by industry too | industry-bound test | Not yet run |
| 4 | Medium | Provider failures undiagnosable | No logging | `Model/MafProcurementModel.cs` | Log error type and HTTP status only | (logging) | Not yet run |
| 5 | Low | AI text could look like verified facts | Label | `RunResponseCard.tsx` | Labelled as AI explanation | frontend tests | Passed (29) |

**How the relevance rule works** (no hardcoded products, works for any industry):
1. The request's main noun (head noun) must be the main noun of the product *name*. So "laptop" does not match "Laptop bag", and "chair" does not match "stapler". Colour, size and model words at the end of a name are ignored.
2. At least half of the request's words must appear in the product's name, description or category. Supplier names and SKUs are not used, so "Pacific Office Supplies" cannot make a stapler an "office" product.
3. Missing information is never guessed. No match means "no suitable match".

Regression tests in `ProductRelevanceTests` (real MAF workflow, scripted model, tiny fictional catalogues):
- Office chairs request does not return a stapler, even when the model picks it.
- Laptops request does not return a bag, charger or mouse.
- Automotive (brake pads) does not return workshop paper towels.
- Nothing relevant gives an honest no-match, with bounded searches and no selection call.
- A cheap irrelevant product cannot win the cheapest fallback.
- A valid relevant candidate is still recommended with the correct backend total.
- A suspended relevant product is not replaced by an approved irrelevant one.
- Rule-level theory cases (11), supplier-name case, and "relevance fails but budget passes" validator case.

Existing test edited (not weakened): the API test's scripted request said the item was "anything", which can no longer match a real product.
It now asks for "stapler" (the product it lists and recommends). Its assertions are unchanged.

## 10. Outstanding limitations
- Backend build and tests unverified since the fixes (no SDK here).
- Live retest of the office-chair request not done; live model name `gpt-5.4-mini` is an unverified default.
- Relevance is word-based. Synonyms ("notebook" for "laptop") are not matched and give an honest no-match. A synonym list or catalogue tags can be added later without changing the design.
- The seeded catalogue has no office chairs, so the original request should now return "no suitable match".
- No authentication or rate limiting; clarification context is in memory only; delivery time, shipping, tax and quality are reported unknown.

## 11. Final Phase 5 exit decision: **PARTIAL**
Not PASS, because acceptance criteria 7 and 8 (backend restore/build/tests) and 4 (relevance verified) have no run evidence,
and the live retest is outstanding. Not BLOCKED: no known critical defect remains in the code on inspection, and the frontend passes.
To reach PASS: green backend run, then re-run "Recommend 10 office chairs under NZD 3000." live and record the result here.

## 12. Phase 6 readiness
Not yet. After the items in section 11, the explicit tool and workflow boundaries make VSL governance a natural next phase.
