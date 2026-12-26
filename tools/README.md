# Windows verification and performance

[Build the client](../README.md#build-and-run) · [Prepare a benchmark checkout](../docs/verification.md#interpret-the-results) · [Workload budgets](budgets.json) · [Rebuild a package](../docs/verification.md#rebuild-the-package)

A release requires a passing report for the exact source revision and a clean rebuild. A failed or inconclusive comparison blocks promotion. [Windows verification](../README.md#windows-verification) records the last checked builds.

## Choose a check

Run these commands from the repository root. Start with the [Windows prerequisites](../README.md#build-and-run). The first build populates the dependency caches.

| Command | What it checks |
| --- | --- |
| `python tools/build.py` | Assemble the Windows desktop and verify the wallet and lab versions |
| `python -m unittest discover -s tools` | Test the verification scripts |
| `python tools/build.py --tools` | Build and exercise the [offline CLI](../testnet/cli/README.md) separately |
| `python tools/sdk.py` | Build a [Rust SDK](../testnet/sdk/README.md) consumer outside the workspace and check 34 outcomes across both networks |
| `python tools/playground.py --check` | Run the [proof editor](../playground/README.md) with the local compilers, isolation checks and timing limits |
| `python tools/check.py` | Run the full gate in a clean, prepared benchmark checkout |

Install `grpcio` for loopback replay. The [compiler setup](../playground/README.md#build-and-check) pins Lean 4.37.0, Rattle 0.4.0 and Z3 5.1.0.

The gate and SDK checks use the checkout's own `target` directory by default. Set `zec.cargoHome` in local Git config to share downloaded dependencies. If you set an external build directory with `zec.target` or `CARGO_TARGET_DIR`, each checkout gets a separate subdirectory. The local Git setting takes precedence.

Historical CLI and workload builds use separate Cargo targets under `target/refs` for each reference commit. This keeps older artifacts out of the candidate build, including on the next run. The first build of each reference takes longer. Compilation stays outside the measured intervals.

The gate stores local reports and reference executables under `.git/zec-gate`. Keep each accepted report with its matching binaries. The desktop comparison checks their hashes before timing. Follow the [reference setup](../docs/verification.md#interpret-the-results) before running comparisons on a new machine.

## How a comparison passes

Compare the candidate with the original workload and the previous reference on the same machine. Each metric has to pass separately.

| Metric | Relative limit |
| --- | --- |
| Latency | At most 5% slower |
| Throughput | At most 5% lower |
| Peak working set | At most 10% higher |

The [paired runner](perf.py) alternates execution order. For most workloads it checks the candidate median against the absolute budget and counts pairs inside each relative limit. It extends an inconclusive run according to this table. The [desktop startup comparison](desktop.py) uses the same pair counts for time and memory, with separate absolute limits on every run.

| Pairs completed | 9 | 17 | 31 | 61 | 121 |
| --- | --- | --- | --- | --- | --- |
| Pairs required inside each limit | 8 | 13 | 21 | 38 | 71 |

Before each side of a Rust or CLI trial, the runner waits for two consecutive half-second intervals at or below 12.5% system CPU use. A minute without a quiet interval stops the run. This wait stays outside the measurement. The runner retains completed trials even when background load returns. File caches may be warm.

### Rust and command line

These are acceptance limits from [budgets.json](budgets.json) and [command_perf.py](command_perf.py). Timing excludes network access. The CLI row includes process startup, input, output and exit.

| Workload | One operation | p95 ceiling | Minimum per second | Peak |
| --- | --- | ---: | ---: | ---: |
| [requests](../core/examples/requests.rs) | Parse an amount from a batch of eight valid and invalid requests | 8 µs | 170,000 | 6 MiB |
| [review](../core/examples/review.rs) | Check normalized outputs across 15 payment cases | 75 ns | 15,000,000 | 6 MiB |
| [inspect](../terminal/examples/inspect.rs) | Decode a recorded quote, verify its signature and inspect the receiver | 450 µs | 3,000 | 8 MiB |
| [proposal](../engine/examples/proposal.rs) | Decode effects and check the identity of an in-memory lab proposal | 3 ms | 400 | 16 MiB |
| [sdk_review](../testnet/examples/sdk_review.rs) | Review a synthetic mainnet proposal including address and transaction ID | 3 ms | 350 | 32 MiB |
| [scan](../lab/examples/scan.rs) | Decrypt two notes in one transaction with prepared keys | 6.5 ms | 180 | 8 MiB |
| [sync](../testnet/examples/sync.rs) | Rewind, scan 64 blocks with 32 compact transactions, commit SQLite state and read the wallet | 80 ms | 16 | 24 MiB |
| [CLI](command_perf.py) | Review a synthetic mainnet proposal in a fresh process | 125 ms | 25 | 36 MiB |

The first three workloads use 5,001 warm blocks. Proposal, SDK review and scan each use 151 samples. Sync uses 31 samples after three warmups. Each CLI trial starts 20 processes. The scan fixture changes with signing randomness. Both sides receive the same payload and the report records its digest.

### Signing, proving and extraction

The [transfer benchmark](../engine/examples/transfer.rs) uses four proof workers. Each cold and warm phase measures 21 signings, one proof and 21 checked extractions. Cold includes proving key setup. Warm reuses the key. Throughput combines the median signing time, key setup, proof and median checked extraction. Peak working set covers the whole child process.

[Transfer comparisons](transfer.py) use two balanced halves. The median ratio in each half must meet the relative limits, and the candidate median must meet the [absolute transfer limits](budgets.json). The runner starts with eight pairs, confirms a failure with at least 16 and extends an unresolved split to 28. The report retains execution order, CPU readings and raw results.

## Desktop workflows

The [desktop checks](desktop.py) exercise native windows with temporary profiles and loopback servers. Times include process exit. The launch probes measure different paths from opening Home.

| Workflow | Time limit | UI peak working set |
| --- | ---: | ---: |
| Home launch, first render and shutdown | 2.5 s | 190 MiB |
| Offline lab launch, first worker reply and layout | 2.5 s | 220 MiB |
| Mainnet wallet launch | 2.5 s | 170 MiB |
| Suite navigation | 6.5 s | 190 MiB |
| Terminal, with checkout exercised separately | 8 s | 170 MiB |
| Mainnet and testnet wallet replays, each | 15 s | 170 MiB |

The Home probe starts with empty profile directories and waits for the first render and an idle dispatcher. It rejects eager loading of other views and counts .NET HTTP, DNS, socket and TLS starts in the desktop process. The Terminal replay checks the counter against a known HTTP request. This check does not cover native traffic, other processes or later background activity.

Wallet replays delay the server status reply by 400 ms. Activity and Receive must stay usable during a rescan. Payment, backup, profile and source controls stay disabled. A dispatcher pause above 250 ms fails the test.

The offline lab smoke test checks responsiveness during proving, recovery, an outage and a rollback. It allows 500 ms between dispatcher ticks and 220 MiB including offscreen captures. The separate [lab process test](workflow.py) requires a first status within one second, at most 16 ms of idle CPU in half a second and at most 10,000 bytes for one confirmed session. It also checks duplicate authorization and a damaged block marker.

The [payment replay](payment_replay.py) gives the packaged wallet worker 60 seconds for profile creation, proof generation, recovery, interrupted submission and balance checks. Only a loopback server receives the synthetic transaction. The release rebuild repeats the workflow.

## Payment proofs and editor

The [policy matrix](../core/examples/policy_cases.rs) runs seven output variants for each of 1,500 combinations of funding, amount, fee cap and fee. [Lean](../proofs/Review.lean) compares all 10,500 Rust decisions. [Rattle](../proofs/change.rt) checks 13 arithmetic obligations with Z3 and 16 selected Rust results. The [proof checks](proofs.py) must reject an altered decision and an incorrect fee calculation. The models assume decoded outputs and a caller-supplied fee cap. The SDK separately checks the transaction and applies its 2,000-zatoshi ceiling. Proof tools stay outside the wallet's payment path.

Each [fixture row](../fixtures/payments.txt) lists funds, amount, fee cap, fee, two receiver and value pairs, then the decision. Receivers 1, 2 and 3 mean recipient, owned change and foreign receiver. Decision 1 means approval.

The [editor checks](playground.py) cover compiler changes, process isolation, invalid drafts, cancellation and stale results. First render must take at most 2.5 seconds from managed startup, compiler verification at most 20 seconds and cancellation at most one second. The UI working set cap is 200 MiB.

| Example | First test | Next two tests, each | Job peak commit |
| --- | ---: | ---: | ---: |
| Lean | 3 s | 2 s | 600 MiB |
| Rattle | 1 s | 500 ms | 64 MiB |

## Package integrity

Each package build regenerates desktop markup with `dotnet build --no-incremental`. Reusing the previous WPF output after a partial XAML change can leave an extra generated helper in the assembly. The clean rebuild still checks every file and the archive byte for byte.

The desktop, wallet and lab have independent versions. The [wallet policy manifest](../testnet/policy/Cargo.toml) keeps the shared source inside Cargo's workspace dependency graph so the crate identifier stays stable across checkout paths. The gate compares both policy manifests.

The [release step](release.py) checks the candidate's report, rebuilds the desktop, CLI and editor from source and compares digests. The developer CLI verifies the ZIP against the rebuilt archive. Its tests include a damaged file, a missing file and a mismatched digest. The editor and compiler copies stay outside the desktop ZIP.
