# ZEC Client Rust SDK

[Desktop client](../../README.md) · [Command line](../cli/README.md) · [Review implementation](src/lib.rs) · [Integration checks](#test-the-integration)

Use `zec-client-sdk` to review an unsigned Zcash V7 payment on mainnet or testnet. The wallet runs the same checks before showing a review and again before signing. The review runs in memory without a wallet database, spending key, network connection or prover.

**Use the SDK** when a signer needs a typed review with a transaction ID and expiry. **Use the CLI** when another process only needs a verdict and an amount summary.

## Add the SDK

Use a local checkout of this repository and point your application's Cargo manifest to the SDK. Keep the checkout intact. The SDK depends on the same payment policy source as the desktop client.

```toml
[dependencies]
zec-client-sdk = { path = "../zec-client/testnet/sdk" }
```

The [manifest](Cargo.toml) uses a local path to the [shared payment policy](../../core/src/review.rs). The example path assumes your project and `zec-client` are siblings. The `testnet` directory contains both networks. Choose the network explicitly for every review.

To use the optional JSON adapter, add `features = ["json"]` to the dependency's inline table.

## Check a proposal

A PCZT is a partially created Zcash transaction. Construct the expected payment from your own trusted data. Keep the amount and receiver from the user's request, the change address and selected notes from your wallet, and the height and anchor from the selected chain. Never trust a proposal to specify its own approval criteria.

```rust
use zec_client_sdk::{Expected, Network, Pczt, Refusal, Review};

fn review_mainnet(bytes: &[u8], expected: Expected<'_>) -> Result<Review, Refusal> {
    if expected.network != Network::MainNetwork {
        return Err(Refusal::Network);
    }
    let proposal = Pczt::parse(bytes).map_err(|_| Refusal::InvalidProposal)?;
    expected.review(&proposal)
}
```

The [example consumer](examples/review.rs) reads a single request over a private pipe. Build it from the repository root after the [initial build](../../README.md#build-and-run).

```powershell
cargo build --locked --release --manifest-path testnet/sdk/Cargo.toml --features json --example review
```

### JSON request

The [JSON reader](src/json.rs) expects exactly one object, rejects unknown fields and accepts at most 512 KiB. Use integer zatoshis for amounts. A PCZT can disclose note data, spends and receivers. Keep the request out of command arguments, logs and issue reports.

| Input field | Meaning |
| --- | --- |
| `network`, `target` | Explicit `main` or `test` and the expected target height |
| `recipient`, `payee` | Canonical Orchard-only unified address and its 43-byte receiver in hex |
| `amount`, `funds` | Requested amount and sum of selected note values |
| `change_receiver` | Internal 43-byte receiver in hex |
| `fee`, `max_fee` | Expected fee and caller's ceiling. The SDK also enforces a 2,000-zatoshi cap |
| `anchor`, `nullifiers` | A 32-byte array and a list of one or two distinct 32-byte arrays |
| `pczt` | Hex encoding of the unsigned, finalized proposal |

The example prints `payment`, `fee` and `change` on success. It exits with code 1 for a refusal and 2 for invalid or oversized input. The [CLI](../cli/README.md#review-a-v7-payment) adds a network label and an explicit `ok` field.

## Interpret the result

| Result | How to handle it |
| --- | --- |
| `Ok(Review)` | Bind approval to the network, transaction ID, recipient, amount, fee, change, target height, expiry and number of inputs. Recheck the proposal before signing. |
| `Err(Refusal)` | Stop. A reason such as `Network`, `WrongInput`, `Receiver`, `Amount`, `Fee` or `Change` identifies the failed check. |

### Wallet checkout context

`Expected::review` sets `purchase` to `None`. For a Zilk Road order, the [wallet](../src/payment.rs) attaches the item number, listing ID and order deadline to its local review. The deadline is separate from the transaction expiry height. These fields stay outside the transaction and memo. The JSON reader does not accept a `purchase` field.

### Scope

The checks cover the supported NU8 branch, transaction structure, expected anchor and input identifiers, fee, and shielded payment and change outputs. Supply the proposal after IO finalization and before the wallet signs. Finalization signs padding. The selected input identifiers must match exactly the spends still awaiting signatures. The Ironwood spends minus outputs must equal the fee. The caller supplies the trusted context. The SDK does not establish ownership or spendability of the inputs, validate the chain, prove the transaction, or guarantee that a node will accept it. The wallet performs additional checks during [signing and submission](../../PAYMENTS.md).

## Test the integration

After [setting up the build](../../README.md#build-and-run), run `python tools/sdk.py` from the repository root. It builds a fresh consumer outside the workspace and runs it against temporary proposals generated by the wallet tests. The 34 comparisons cover both networks, including padded input lists, altered proposals and malformed encodings. The ledger tests also check a two-note payment and reject the omission of either note. The [full gate](../../docs/verification.md) separately measures the in-memory review call.
