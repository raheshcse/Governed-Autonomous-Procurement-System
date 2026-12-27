# VerbaLedger compatibility harness

## Purpose

A small console program that checks how the `SuperSemantics.Vsl` 0.2.0 ledger (`VerbaLedger` with a JSONL file) behaves on the machine it runs on.
It helps to answer one question: where can an application rely on the SDK, and where does it need its own protection?

- It is **not** part of `Procurement.slnx`, and the application does not reference it.
- All data it writes is made up. It never opens project data, a database or an application ledger.

## Prerequisites

- .NET SDK **10.0.404**. The `global.json` at the repository root pins this exact version.
- Access to nuget.org for the first restore.
- Some free space in the temporary folder. The largest test file is about 55 MB.

## Run it

From the repository root:

```powershell
dotnet run --project backend/tools/VerbaLedgerCompatibility
```

- A run can take a minute or two. One scenario waits about 30 seconds on purpose, to measure how long a blocked write waits.
- The program starts copies of itself and stops some of them abruptly. This is part of the tests.
- The report (`results.md`) and the test ledgers go to a new folder in your temporary folder. The console shows both paths. Delete that folder when you have finished.
- To choose the report file, add `-- --out <path>`. Use a path outside the repository.
- Exit code `0` means every scenario behaved as expected. `1` means at least one did not.

## What it checks

| Group | Subject |
|---|---|
| A | Appending, reopening, file format, `fsync` |
| B | Which payload value types are accepted, refused or unsafe |
| C | Writing from several threads and processes |
| D | Locks, and how long a blocked write waits |
| E | Interrupted, damaged, shortened or edited files |
| F | Missing, read-only or held files, and a clock that moves backwards |
| G | Size and speed (observations only) |
| H | Ledgers written elsewhere |

In the report, **"AS EXPECTED" means the SDK did what its source code says. It does not mean the behaviour is safe.** Read the observed text of each scenario.

## The fixture

`fixtures/linux-dotnet10.jsonl.b64` is a 12-entry ledger with made-up content, written by this program with .NET 10 on Linux.
Scenario H1 decodes it, verifies it on your machine and adds two entries. This checks that a ledger written on Linux can be read and continued elsewhere.

- It is stored as base64 so that Git line-ending settings cannot change its bytes. The `.gitignore` has an exception that keeps it in the repository.
- If the file is missing, H1 is skipped without a warning.
- `-- make-fixture <path>` creates a new one. Run it on Linux only, or H1 no longer tests what it says.

## Optional: vendor test vectors

Scenarios H2 and H3 compare against output from the Python `vsl-core` library. They need a vector file that is **not included** here, so a normal run skips them (44 scenarios).
To run them: `-- --out <report path> --vectors <vector file>`, in that order.

## Limitations

- Results apply only to `SuperSemantics.Vsl` 0.2.0, on the operating system, runtime and file system used for the run. Network drives are not tested.
- Stopping a process is not the same as a power cut. Power loss is not tested.
- Timings are observations from one machine, not benchmarks.
- `ChainCheck.cs` is a second check written for this program, so that an SDK mistake is less likely to hide itself. It is not an independent audit or a production verifier.
- It does not test digital signatures, who wrote an entry, or an attacker who rewrites the whole chain.
- Some file-permission results (F3) are not meaningful when the program runs as `root`.
- A clean run does not show that an application using the SDK is safe.

The harness has been checked on Linux. Windows verification is not claimed.
