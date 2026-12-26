# ZEC Client proof playground

[Desktop client](../README.md) · [Lean model](../proofs/Review.lean) · [Rattle contract](../proofs/change.rt) · [Verification limits](../tools/README.md#payment-proofs-and-editor)

Edit a Lean theorem or a Rattle contract on Windows x64. Run a test against your draft, inspect the result beside the source and check which assumptions the proof depends on. The editor runs separately from the desktop client. Changing a draft leaves wallet behavior unchanged.

![Lean editor showing the conservation theorem, passing test cases and reported axioms](../docs/playground.png)

## Build and check

Use a trusted checkout and trusted local compilers. Install the [Windows build dependencies](../README.md#build-and-run) and the following tools.

| Tool | Version | Setup |
| --- | --- | --- |
| [Lean](https://github.com/leanprover/lean4) | 4.37.0 | Install through elan with `elan toolchain install leanprover/lean4:v4.37.0` |
| [Rattle](https://github.com/RattleSolana/rattlec/tree/f30515352763d2b5f4cd2679c99a8e0f5185b220) | 0.4.0 | Use the linked compiler revision. Place `rattlec.exe` on PATH or set `git config --local zec.rattle` to its full path |
| [Z3](https://github.com/Z3Prover/z3) | 5.1.0 | Place `z3.exe` on PATH or set `git config --local zec.z3` to its full path |

From the repository root, run the isolated test suite before opening the editor.

```powershell
python tools/playground.py --check
.\target\ZecPlayground\ZecPlayground.exe
```

Allow about 1 GiB for the local compiler copy. Use a short path on a local NTFS drive. The build reads your installed compilers, checks their versions and embeds a digest of the selected files in the editor. It grants restricted application packages read and execute access to the new copy. It leaves your installed tools alone. After changing compilers, move the old `target\ZecPlayground` directory aside and rebuild. Tool versions and a local digest cannot establish the provenance of the original installation.

## Try the examples

Select a language, then use **Blank** to paste your own source or **Load example** to restore the sample. Each language keeps its own draft in memory. Closing the window discards both. Each action has a separate status. The latest diagnostics replace the previous output. Editing the source, target declaration or test rows cancels active work and marks old results stale.

| Action | Lean | Rattle |
| --- | --- | --- |
| Build | Check the module with warnings treated as errors | Compile with required proofs and reject unproved call sites |
| Run tests | Call `main`. The example reads 15 cases from `fixtures/payments.txt` | Turn each row into a contract about a specific call and check it with Z3 |
| Inspect proof | Append `#print axioms` for the named declaration | List the source obligations, assumptions and solver result for the whole module |

### Reproduce a fee refusal

Choose **Rattle + Z3** and **Load example**. The `reviewed` function takes funds, payment, fee cap and fee in zatoshis. Each row ends with the expected change. Zero means refusal.

```text
3000000 2000000 2000 2000 = 998000
3000000 2000000 1999 2000 = 0
2002001 2000000 2000 2000 = 1
```

1. Choose **Run tests**. The first row leaves 998,000 zatoshis. The second exceeds the fee cap by one. The third leaves one zatoshi.
2. In the first row, change the third number to `1999` and leave the expected change at `998000`. Run the tests again to see the counterexample.
3. Set the expected change to `0` and rerun. The revised row now agrees with the refusal rule.

Enter up to 16 rows with one to eight unsigned 64-bit arguments and a single `u64` result. The editor checks generated contracts at source level and discards the compiled sBPF object without running it.

### Inspect a Lean theorem

Choose **Lean 4**, load the example and select **Inspect proof** with `conserved` in the declaration field. Inspect the axioms listed in Diagnostics. The theorem assumes two decoded outputs. It says nothing about whether the decoder found the correct outputs.

### Release checks

The [release gate](../tools/proofs.py) separately compares the checked-in Lean model with 10,500 generated Rust decisions. Rattle checks 13 source obligations and 16 concrete Rust results. These checks run outside the wallet. Custom drafts do not replace either release model.

Lean includes Init and Std. Enter a simple ASCII identifier for the theorem or Rattle test function. External packages, project scripts, network imports and local user files are outside the supported workflow.

## Trust and resource limits

Treat every draft as executable. Lean can run code during checking. The plain text editor starts no language server. On the first check, the editor hashes the local compiler set and watches it for changes. Detected changes invalidate the session. Each action creates a fresh Windows [Less Privileged AppContainer](https://learn.microsoft.com/windows/win32/secauthz/implementing-an-appcontainer) with the registry read capability needed by the compiler runtimes. The launcher checks the suspended process token before resuming it. It passes a minimal environment, two pipe handles and no wallet interface or network capability. The compiler reads a temporary source copy. It writes build output inside its disposable Windows profile.

| Resource | Per action |
| --- | --- |
| Source and output | 64 KiB each |
| CPU and elapsed time | 20 CPU seconds and 30 seconds elapsed after launch |
| Job memory | 1.5 GiB committed across at most six processes |
| Editable test rows | 4,096 characters |

**Cancel** terminates the job including child processes. The editor removes the source directory and profile after normal completion or cancellation. Crashes can leave local copies. There is no disk quota or secure erasure. The sandbox relies on Windows access controls, the host and trusted tools. It has not had independent security review. Keep secrets and wallet data out of drafts. For hostile code, use a disposable offline machine without credentials.

A completed action means the process returned success. Custom code can produce arbitrary output. Inspect assumptions, axioms and proof scope. A source-level result cannot establish the correctness of compiled programs, the Rust wallet or the network. The repository's separate release tests run trusted, checked-in models directly. Never paste untrusted code into those files.
