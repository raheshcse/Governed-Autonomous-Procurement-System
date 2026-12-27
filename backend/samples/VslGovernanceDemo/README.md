# VSL Governance Demo (learning sample)

A small, isolated console app that shows the **real** `SuperSemantics.Vsl` 0.2.0 .NET SDK on a procurement decision.
It is a standalone learning example: it shows the VSL constructs in a small, readable program, separate from the procurement application's own governance code (`backend/governance/`).

- Uses only `SuperSemantics.Vsl`. It does **not** use `SuperSemantics.Vsl.AgentFramework` or Microsoft Agent Framework.
- No LLM, no network, no database, no real data. All suppliers and amounts are fictional.
- The "protected action" only records an approval in memory. **No purchase order is created or submitted.**
- Not part of `Procurement.slnx`. Nothing in `src/` references it.

## Layout

```
backend/samples/
├── VslGovernanceDemo/              the console app
│   ├── Program.cs                  runs three scenarios and prints the evidence
│   ├── Domain/                     ProcurementRequest, DemoScenarios (fixed test inputs)
│   ├── Governance/
│   │   ├── ProcurementPolicy.cs    the VSL constructs + the Gamma monitor
│   │   ├── GovernedProcurementRunner.cs   gates -> action -> ledger, in the right order
│   │   └── GovernanceOutcome.cs
│   ├── Actions/ProposalApprovalAction.cs  the protected action (simulated)
│   ├── Reporting/                  console output, ledger reading helpers, tamper copy helper
│   └── sample-data/                JSONL ledger files are written here (one file per run)
└── VslGovernanceDemo.Tests/        xUnit tests (temp folders only, never sample-data)
```

## Prerequisites

- .NET SDK **10.0.404**. The `global.json` at the repository root pins this exact version.
- Access to nuget.org for the first restore (`SuperSemantics.Vsl` 0.2.0 and, for the tests, xUnit).
- No API key, database or other service.

## Run it

From `backend`:

```powershell
dotnet restore samples/VslGovernanceDemo.Tests/VslGovernanceDemo.Tests.csproj
dotnet build samples/VslGovernanceDemo.Tests/VslGovernanceDemo.Tests.csproj --no-restore
dotnet test samples/VslGovernanceDemo.Tests/VslGovernanceDemo.Tests.csproj --no-build
dotnet run --project samples/VslGovernanceDemo/VslGovernanceDemo.csproj
```

Optional: add `-- --data-dir C:\some\folder` to the `dotnet run` command to write the ledger elsewhere. The exit code is 0 only if every demo expectation was met.

The tests and the demo have been checked on Linux. Windows verification is not claimed.

## The three scenarios

Gamma is a headroom ratio: `budget / total cost`. 1.0 is break-even.

| # | Request | Gamma | Supplier | Result |
|---|---|---|---|---|
| 1 | 40 helmets, total 800.00 of 1,000.00 NZD | 1.25 (needs > 1.1) | Approved | **Allowed**, action runs |
| 2 | 49 helmets, total 980.00 of 1,000.00 NZD | 1.02 | Approved | **Denied by the PreNode** (within budget, but too little margin) |
| 3 | 40 helmets, total 800.00 of 1,000.00 NZD | 1.25 | Suspended | **Denied by the Invariant** (hard rule, margin is irrelevant) |

## Execution flow

1. `ProcurementPolicy` builds a `GovernanceAuthority`, a `PreNode`, an `Invariant`, a `TerminalState` and a `Specification`.
   The specification follows the SDK's required order: `Proofing` (verified) -> `Binding` (needs verified proofing) -> `Activate()` (needs a binding).
2. `GovernedProcurementRunner` compiles each gate with the SDK's `PlainReferenceAdapter`. Invariant first, then PreNode.
3. For each request, in order:
   1. The **Invariant** rule runs. It writes a gate-decision record (`WriteGateDecision`) and returns true or false.
      False raises `InvariantViolationException` (names the terminal state `supplier-policy-halt`).
   2. The **PreNode** monitor builds a `GammaEstimate`, writes a gate-decision record with that estimate and the threshold, and returns it.
      The gate compares it; an insufficient estimate raises `AutomationDeniedException`.
   3. Any denial **stops the run**. The protected action is never called, and no action record is written.
   4. If both gates returned normally, the protected action runs, then the runner writes the action record (`WriteAction`).
4. Every record for one decision uses the same `decisionId`.
5. The runner reads `ledger.Enforcement(decisionId)` and `ledger.VerifyIntegrity()` and reports them.

## PreNode versus Invariant

| | PreNode | Invariant |
|---|---|---|
| Kind of rule | Soft, quantitative: "is the margin big enough?" | Hard, yes/no: "is this ever allowed?" |
| Input | A `GammaEstimate` from your monitor | A true/false rule |
| Threshold | Yes, strictly greater than `max(threshold, 1 + delta)` | None |
| On failure | `AutomationDeniedException` (a Fallback such as retry is part of the model) | `InvariantViolationException`, straight to a `TerminalState`, no Fallback |
| Demo | `budget-headroom` | `approved-supplier-only` |

Scenario 3 shows the difference: the margin is fine (1.25), and the proposal is still refused.

## Who does what for Gamma

- **VSL does not measure Gamma.** It only compares an estimate with a threshold (`GammaEstimate.Sufficient`).
- **The application's monitor supplies it.** Here that is `ProcurementPolicy.EstimateGamma`: budget divided by total cost.
- Gamma is **not** an LLM confidence score. A raw 0 to 1 confidence must not be passed as Gamma.
- The monitor must return `0.0` for missing or impossible input, so the gate **fails closed** (the demo does this for zero quantity, price or budget, and for arithmetic overflow).
- The monitor declares its own estimation error (`DeclaredEstimationError = 0.05`). Leaving it at 0 would claim the estimate is exact. The value 0.05 is an example for this demo, not a recommendation.
- Exactly on the bar does **not** pass (a test shows 1.1 against a 1.1 threshold failing).

## Why the ledger must be written explicitly

Compiling and calling a gate is the only automatic part. **Nothing writes to the ledger unless your code does.**
In this demo that is `WriteGateDecision` (inside the monitor and the rule) and `WriteAction` (after the action runs).
The tests show what happens otherwise:

- A gate allow with **no** action record: `NotObserved`. The ledger cannot tell whether the action ran.
- An action record with **no** gate record, or after a deny: `AfterAction`. The gate did not hold that action.
- A deny with no action: `BeforeAction`. The gate held.

An app that never writes has working gates and **no audit trail**, and the SDK cannot tell the difference.
`Enforcement` is computed from the order of the ledger records, never declared.

## What a valid ledger does not prove

`VerifyIntegrity()` re-computes every hash and chain link. A pass means the **records were not altered** since they were written.
It does **not** prove that the procurement action was correct, that the Gamma estimate was honest, or that the policy was a good one.
It also cannot detect truncation by itself (the SDK suggests an external witness for `CurrentCheckpoint()`).
The demo shows this on an edited **copy** of the ledger; the real file is untouched.

## Notes on the SDK (what I found, and what I am not sure about)

- I read the source of `supersemantics/VSL-Core.NET` at the 0.2.0 state and the README/CHANGELOG, not the compiled NuGet package.
- The `PlainReferenceAdapter` puts the fixed identity key `"conformance-test"` into the exceptions it throws. The demo therefore does not use `exception.IdentityKey`; it uses its own gate names. A real adapter should supply the real identity.
- Gate decisions are written by the monitor/rule here, as in the SDK's README. If the ledger write itself fails (for example a broken chain), the gate throws and the action does not run (a test covers this). If the write fails **after** the action ran, the action would be unrecorded. A production design needs a plan for that case.
- I did **not** call `ledger.Audit()`. It checks that drift-flagged records are followed by a `PRE_NODE` entry, and so on. A denied gate record is drift-flagged, so a plain run like this would report that check as failed. Whether an application should also write `PreNode` and `Verification` entries is a design choice that this sample does not settle.
- Gate-decision and action records are both `MONITOR` entries. The payload (`primitive_name` and `allowed`, or `action`) tells them apart.
- The constructors that take an `AssuranceBasis`, and `AssuranceLevel`, are deprecated. This sample uses none of them, and the build treats warning CS0618 as an error.

## About the sample-data folder

Each run of the demo writes a new `procurement-governance-<UTC time>.jsonl` ledger file, with a `.lock` file next to it. They contain only fictional data.

These files are run output, not source. The repository `.gitignore` keeps them out of Git. Only the empty `.gitkeep` file is kept, so that the folder exists in a fresh copy.
