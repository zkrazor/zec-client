<p align="center">
  <img src="docs/ghost.svg" width="80" height="80" alt="ZEC Client ghost">
</p>
<h1 align="center">ZEC Client</h1>
<p align="center">
  A performance-first Zcash desktop client for shielded payments, portfolios and on-chain markets.
</p>
<p align="center">
  <a href="#build-and-run">Build</a> ·
  <a href="FIRST-RUN.md">First run</a> ·
  <a href="#explore-the-terminal">Terminal</a> ·
  <a href="#verify-a-payment-offline">Payment lab</a> ·
  <a href="testnet/sdk/README.md">Rust SDK</a> ·
  <a href="testnet/cli/README.md">CLI</a> ·
  <a href="playground/README.md">Playground</a> ·
  <a href="#privacy-model">Privacy</a> ·
  <a href="#performance">Performance</a> ·
  <a href="CHANGELOG.md">Changelog</a> ·
  <a href="LICENSE.md">MIT</a>
</p>

> [!WARNING]
> **Windows x64 · 0.1.0-beta.9 · Unreleased**
>
> Home opens on mainnet. Transactions there spend real ZEC. This development build is unsigned, experimental and unaudited. Start with `--lab` for offline evaluation or `--testnet` for test coins. [Windows release checks remain open.](#windows-verification)

![ZEC Client Home showing three locked example wallets, a ZEC price chart and shortcuts to NFTs, swaps and trading pairs](docs/mainnet.png)

*Home with example profiles. Both market screenshots show Coinbase Exchange data loaded over Tor on 26 December 2026.*

ZEC Client scans compact blocks on your machine and signs payments locally. Use your own lightwalletd server or approve the displayed public server for one action. If the local server goes down, the wallet keeps its last checkpoint and asks before switching. You can still read saved activity and copy your receive address during a scan.

The desktop keeps **Home, Wallet, Terminal, NFTs, Lab and Testnet** in one window. Switch with **Ctrl+1** through **Ctrl+6**. Press **Ctrl+L** to lock both wallets, clear private terminal fields and close checkout.

## Build and run

Use a Windows x64 machine with the following tools.

| Tool | Requirement |
| --- | --- |
| [Git](https://git-scm.com/install/windows) and [Python](https://www.python.org/downloads/windows/) | Git for Windows and Python 3.9 or later |
| [Rust](https://rustup.rs/) | 1.100.1 with the x64 MSVC toolchain, [C++ build tools and Windows SDK](https://visualstudio.microsoft.com/visual-cpp-build-tools/) |
| [.NET SDK](https://dotnet.microsoft.com/en-us/download/dotnet/10.0) | x64 version **10.0.405** pinned by [desktop](desktop/global.json) and [checkout](checkout/global.json) |
| [WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/) | Required for embedded marketplace sign-in |

Run these commands in PowerShell. The last line opens the offline lab with synthetic funds. Omit `--lab` to open Home.

```powershell
git clone https://github.com/zecclient/zec-client.git
Set-Location zec-client
python tools/build.py
.\target\ZecClient\ZecClient.exe --lab
```

The build fetches the locked Rust workspaces, restores WebView2 through NuGet and assembles the desktop, checkout and four Rust executables in `target\ZecClient`. Keep this directory together. To run the unsigned build on another Windows x64 machine, install the .NET 10 Desktop Runtime there. No node, API key or theorem prover is required to run the lab.

| Start from the build directory | What opens | Network activity |
| --- | --- | --- |
| `ZecClient.exe` | Home with local wallets, [activity](FIRST-RUN.md#find-a-payment) and shortcuts | Starts offline |
| `ZecClient.exe --mainnet` | [Shielded wallet](PAYMENTS.md) on Zcash mainnet | Local or single-use public sync and broadcast |
| `ZecClient.exe --lab` | [Payment lab](FIRST-RUN.md) with two synthetic accounts | Offline |
| `ZecClient.exe --testnet` | [Testnet wallet](PAYMENTS.md) with separate accounts and test coins | Local or single-use public sync and broadcast |
| `ZecClient.exe --terminal` | [Terminal](TERMINAL.md) with address inspection, QR requests, public chain data and external swaps | Local tools work offline. Live data is opt-in. |

## Explore the terminal

Home and Terminal use Tor by default for Coinbase price charts. The first request starts a separate [Arti worker](transport/src/main.rs) and may take a minute. A failed connection pauses the refresh. Only Home can offer a [one-time direct connection](FIRST-RUN.md#price-privacy). **This protection covers Coinbase charts only.** Other public providers and wallet servers can still see your IP.

Open **Terminal** with **Ctrl+3**. It starts offline and works with the wallet locked. Choose **Markets** and select **24 hours** or **30 days** to load a chart. Drag between closes to measure a move, Shift-click to mark a price and right-click to clear. Amounts entered for conversion stay local.

![Terminal Markets showing the hourly ZEC/USD chart, last price, daily range and local conversion fields](docs/terminal.png)

Network, Markets, Portfolio, Venues and Curves support optional one-minute updates. On Venues, only the selected pool's chart and trades refresh. Switching pages or a failed automatic refresh stops polling.

| View | What you can do | Source |
| --- | --- | --- |
| Network | Inspect a mainnet block, compare pool balances and check the shielded share of supply | Local Zebra RPC or one-time ZecBlock access |
| Markets | Chart ZEC/USD, compare the price with its 24-hour range and convert an amount locally | Coinbase Exchange |
| [Portfolio](TERMINAL.md#portfolio) | Keep native and bridged ZEC separate, save public Solana addresses and compare balances between readings | Local wallet or Solana RPC |
| [Venues](TERMINAL.md#venues) | Check bridged ZEC supply, pool charts, recent trades and perpetual funding. Compare Solana swap estimates. | Solana RPC, GeckoTerminal, Hyperliquid and Jupiter |
| [Curves](TERMINAL.md#curves) | Check Pump.fun curves priced in bridged ZEC, inspect reserves and estimate impact. Browse [launches and runes](TERMINAL.md#launches-and-runes). | GeckoTerminal, Solana RPC and ZecTerminal |
| [Swap / Bridge](TERMINAL.md#external-wallet-orders) | Preview rates, review signed deposit terms, track reported transfers and refunds, and save receipts locally | NEAR Intents 1Click |
| [NFTs](TERMINAL.md#collectibles) | Browse zkSNARKs, inspect traits and fixed asks, and review an order in the experimental checkout | Zilk Road |
| [Privacy](TERMINAL.md#address-privacy) | Inspect Zcash receivers or check what a Solana or Ethereum address can reveal | Local |
| [Payments](TERMINAL.md#payment-requests) | Generate a ZIP 321 payment request and QR code | Local |

Invoices show ZEC on mainnet, TAZ on testnet and synthetic ZEC on regtest. Verify the network, amount and recipient before sharing a request.

### External swaps and marketplace checkout

**Swap / Bridge** searches the [bundled asset directory](TERMINAL.md#quote-checks) by name, network or ID. Previews use public examples. On supported routes, **Use external wallets** requests signed deposit terms for native ZEC paired with SOL, USDC or bridged ZEC on Solana. This opt-in path shares both addresses with 1Click and requires transparent Zcash. You send from an external wallet. A provider report alone cannot establish settlement. Read the [external wallet guide](FIRST-RUN.md#review-an-external-swap) before requesting terms. Funding, refund and delivery through this interface remain unverified.

**NFTs** opens the zkSNARKs gallery and checkout in the same window. Sign in with Zilk Road, confirm the delivery account and review a fixed-price order. The wallet asks for approval to sign, then asks again before broadcast. This integration uses the marketplace’s web contract. Live order creation, deposit and delivery still need verification. A confirmed transaction alone does not prove ownership.

## How a payment works

Start with [wallet setup and recovery](FIRST-RUN.md#create-a-wallet-and-verify-recovery). Open a saved profile offline with the backup passphrase. The wallet locks after five minutes without input or when the Windows session locks. [Local storage and recovery](PAYMENTS.md#wallet-and-recovery) describes what remains on disk.

1. **Scan locally.** The wallet checks compact blocks and derives balances from the saved chain. A restored account needs a scan before spending.
2. **Review offline.** Check the network, full address, amount, fee, total, change, transaction ID and expiry.
3. **Sign locally.** The worker unlocks the encrypted backup, verifies account ownership, signs, proves and checks the extracted transaction.
4. **Broadcast once.** Choose the server separately. Pending payments survive restart. Sync to reconcile the mined debit, fee and change.

The current payment builder supports one or two confirmed Ironwood inputs, an Orchard-only unified recipient, positive change and a fee up to 2,000 zatoshis. The displayed balance can include funds the builder cannot spend. Read the [limitations](PAYMENTS.md#supported-payments) before testing.

### Verification status

An earlier packaged build received a shielded mainnet payment and waited for confirmations before spending it. A single-input transfer between two profiles then mined. Both profiles recorded the same transaction ID and height. The sender's debit matched the recipient's credit plus the reviewed fee, and the change matched the signed review.

Each profile was restored from its encrypted backup in an isolated directory. Rescanning reproduced the mined history and balance. The original outbox stayed in place. A backup alone cannot reconstruct pending submissions.

An unfunded mainnet profile scanned 64 blocks. Restoring its encrypted backup offline reproduced the same Orchard-only address and wallet birthday. The restored profile rescanned the same blocks and reached the same checkpoint. Both a wrong passphrase and an altered backup were rejected.

The live payment was submitted once. The lost-response and retry checks used synthetic notes on a local server. The retry submitted identical bytes for the same transaction. These checks cover the native wallet. Marketplace delivery and external swap settlement require separate verification.

## Verify a payment offline

1. Open the lab. If you have used it before, choose **New session**. Alice starts with **0.03** synthetic ZEC. Review a payment of **0.02** to Bob.
2. Check the **0.00002** fee and **0.00998** change. Record the transaction ID.
3. Select **Sign and prove locally**. The Rust engine checks the transaction against the review and saves it as pending.
4. Restart the app. The ID must match. Simulate confirmation, rescan the notes, then roll back the block. The same payment returns to pending without a second signature.

For a scriptable version, close the desktop lab and run `zec-lab.exe`. Enter `help` for the line-oriented command interface. The desktop lab and `zec-lab.exe` share the same local sessions.

## Review a payment from Rust

The [Rust SDK](testnet/sdk/README.md) checks the same V7 proposal as the wallet. Supply your own trusted payment intent and chain context. The expected input identifiers must match the spends still awaiting signatures. Padding cannot count as a selected note. A successful review returns the payment, fee, change, transaction ID and expiry. A refusal identifies which check failed.

Run `python tools/sdk.py` after the build to test the [example consumer](testnet/sdk/examples/review.rs) with temporary mainnet and testnet proposals. These checks work offline. They require no private wallet files or real funds.

## Use the command line

Build the [offline developer tools](testnet/cli/README.md) separately. The example checks two synthetic outputs. The second example returns one zatoshi too little in change. The CLI rejects it and exits with code 1.

```powershell
python tools/build.py --tools
.\target\ZecTools\zec.exe example
.\target\ZecTools\zec.exe example --reject --json
```

From the repository root, use `.\target\ZecTools\zec.exe review --json` to read one proposal and its trusted context from standard input. The command reports payment, fee and change and omits addresses and transaction IDs. Use `.\target\ZecTools\zec.exe verify <archive> <sha256>` to compare a local download against an independently trusted SHA-256 digest.

## Try the proof playground

Install the [compiler dependencies](playground/README.md) and run these commands from the repository root.

```powershell
python tools/playground.py --check
.\target\ZecPlayground\ZecPlayground.exe
```

Select **Rattle + Z3** and choose **Run tests**. In the first test row, change the third number from `2000` to `1999` to lower the fee cap. Leave the fee at `2000` and run the tests again. The claimed change is now wrong, and the solver reports a counterexample.

<details>
<summary>See the Lean editor and the axioms used by the example theorem</summary>

![Lean editor with separate build, test and proof results for the bundled payment example](docs/playground.png)

</details>

### What the proofs cover

| Check | What it establishes |
| --- | --- |
| [Lean](proofs/Review.lean) | For two decoded outputs, approval preserves value, respects the caller’s fee cap and pays the requested receiver in either output order. |
| [Rattle and Z3](proofs/change.rt) | The integer model returns positive change for covered payments within policy. It returns zero for refusal. The strict build checks 13 source obligations. |
| [Rust comparisons](tools/proofs.py) | The release gate checks 10,500 decisions from the wallet’s [shared Rust policy](core/src/review.rs) against Lean, and 16 boundary cases against Rattle. It also requires rejection of an altered decision and a broken fee calculation. |

The wallet runs Rust. These checks run in development. They cover the modeled rules and sampled agreement with Rust. They cannot establish the correctness of transaction decoding, note ownership, signing, consensus or the complete implementation. The editor runs custom drafts in temporary Windows AppContainers. Closing the editor discards both drafts. Keep wallet data and secrets out of drafts.

## Privacy model

| Boundary | Behavior |
| --- | --- |
| Keys | An encrypted age backup holds the seed and initial checkpoint. Restore offline and verify the address before relying on a backup. |
| Local storage | Viewing keys, addresses and payment history remain readable to software with access to the wallet database. The backup passphrase does not lock this database. |
| Sync | The server sees the requesting IP and block range. The client checks network, upgrade, hash links and shielded tree frontiers, then commits each scan atomically. |
| Broadcast | The server receives the signed transaction and can link it to the connection. A retry resends the same bytes. |
| Trust | A light client relies on its selected server for the chain it sees. Use an indexer backed by your own validating node for independent consensus verification. |
| Saved accounts and receipts | Windows protects saved watch-only addresses and swap receipts for the current Windows user. They remain accessible to that user when the wallet is locked. Clearing a lookup leaves saved entries intact. |
| Terminal | Public data and previews are optional. Jupiter receives the selected token pair and amount. External deposits disclose the receiving and refund addresses, amount and pair. Artwork requests reveal visible token numbers to Zilk Road. Select **Text only** before loading to omit those requests. |
| Checkout | Zilk Road sees the delivery account and order. The wallet receives an invoice through a local pipe. The order code and web session stay outside the wallet. |
| Incoming memos | A manual lookup discloses one transaction ID to your selected server. The wallet decrypts the message locally. |

See [chain checks and recovery limits](PAYMENTS.md) and [provider disclosures](TERMINAL.md) before using a public service.

## Performance

For paired workloads, a latency increase over **5%**, throughput loss over **5%** or peak memory increase over **10%** blocks promotion. An inconclusive comparison blocks it too. The desktop workflows and proof playground also have separate time and memory limits.

The [benchmark methodology](tools/README.md) and [absolute budgets](tools/budgets.json) cover compact blocks, payment verification, signing, proving, extraction and desktop startup. Run the [verification steps](docs/verification.md) on the intended machine.

### Windows verification

The [26 December 2026 Windows run](https://github.com/zecclient/zec-client/tree/214f9ffe9be91dc706abe156e8933ac809674cd9) passed all eight workloads against both references. The offline lab launch met the 5% limit in 21 of 31 pairs against the fixed reference and 14 of 17 against the previous build.

| Windows x64 measurement | Elapsed | Peak working set |
| --- | ---: | ---: |
| Home launch, first render and exit | 890 ms | 102.2 MiB |
| Suite navigation | 4.88 s | 140.5 MiB |
| Terminal workflow | 7.11 s | 167.7 MiB |

The Home probe recorded zero managed network attempts. It covers the desktop process through shutdown. The wallet replays measured a maximum UI pause of 33 ms on each network. These are local measurements. Live sync and payment confirmation depend on the network.

**Release qualification remains open.** The clean rebuild of that revision differed in one of 17 desktop files. An incremental WPF build retained a generated helper in `ZecClient.dll`. Package builds now regenerate the markup. Follow the [verification guide](docs/verification.md) to test and rebuild the exact candidate.

## Source map

| Directory | Responsibility |
| --- | --- |
| [core](core/src/review.rs) | Parse payment requests and check integer amounts, fees and change |
| [Rust SDK](testnet/sdk/README.md) | Review a mainnet or testnet proposal offline and return a structured result |
| [Developer CLI](testnet/cli/README.md) | Exercise the output policy, review proposals and check archive digests |
| [engine](engine/src/authorize.rs) | Review, authorize, prove and extract a synthetic shielded transaction |
| [lab](lab/src) | Drive the offline CLI, sessions and simulated outages |
| [testnet](testnet/src) | Scan, recover, sign, submit and reconcile on both networks |
| [desktop](desktop) | Windows interface and process boundaries |
| [transport](transport/src/main.rs) | Open Coinbase price streams through Tor on demand |
| [checkout](checkout) | Embedded account verification and fixed-price Zilk Road orders |
| [terminal](terminal/src) | Decode receivers, build ZIP 321 requests and verify signed quotes |
| [playground](playground/README.md) | Edit, test and inspect custom proof models in a separate application |
| [proofs](proofs) | Lean payment model and Rattle arithmetic obligations |

## Contributing

Start with the [verification guide](docs/verification.md). Keep changes focused and include a failure case for each new behavior. Use synthetic data in tests and bug reports. Never include a seed, viewing key, wallet database, API token or personal transaction in an issue or pull request.

Released under the [MIT license](LICENSE.md).
