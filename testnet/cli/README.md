# ZEC Client CLI

[Desktop client](../../README.md) · [Rust SDK](../sdk/README.md) · [Command source](src/main.rs) · [Exit codes](#exit-codes)

`zec.exe` runs offline. It has no wallet selection, passphrase prompt, signing or broadcast command. The separate `zec-lab.exe` manages the [offline payment lab](../../README.md#verify-a-payment-offline).

| Command | Input | Check |
| --- | --- | --- |
| `zec example [--reject]` | Built-in amounts | Validate two synthetic outputs against the payment policy |
| `zec review` | One JSON object on standard input | Check a V7 proposal against independently supplied expectations |
| `zec verify ZIP SHA256` | File path and expected digest | Compare file bytes with a trusted SHA-256 digest |

Append `--json` as the last argument for machine-readable output. Use `zec --help` for usage and `zec --version` for the installed CLI version.

## Build and try it

Run in PowerShell from the root of a [configured checkout](../../README.md#build-and-run). The `--tools` build produces the CLI separately and runs its smoke tests.

```powershell
python tools/build.py --tools
$zec = (Resolve-Path .\target\ZecTools\zec.exe).Path
& $zec example --json
& $zec example --reject --json
$LASTEXITCODE
```

The first check pays 2,000,000 zatoshis from 3,000,000 with a fee of 2,000. The second returns one zatoshi too little. The final exit code should be **1**.

```json
{"change":998000,"fee":2000,"network":"example","ok":true,"payment":2000000}
```

```json
{"error":"Change","ok":false}
```

The `example` command exercises the output policy. Use `review` for input selection, network, expiry and transaction checks.

## Review a V7 payment

Pipe a single [SDK request](../sdk/README.md#json-request) into `zec review --json` and close the pipe. Use `main` for mainnet or `test` for testnet. Supply the trusted context independently of the unsigned proposal. List only selected notes. Padding is rejected. The input limit is 512 KiB.

The Python example runs from the repository root. It keeps the request out of shell history, waits for the process to exit and treats any rejection as a failure.

```python
import json
import subprocess

def check_payment(trusted_request):
    result = subprocess.run(
        [r"target\ZecTools\zec.exe", "review", "--json"],
        input=json.dumps(trusted_request).encode(),
        capture_output=True,
        timeout=10,
    )
    reply = json.loads(result.stdout)
    if result.returncode or reply.get("ok") is not True:
        raise ValueError(reply.get("error", "Review failed"))
    return reply
```

Success reports the network, payment, fee and change. The output omits the address, transaction ID, note identifiers and PCZT. Use the SDK when you need the full review for a separate approval step. The command does not authorize spending or prove that a payment is mined.

## Verify a download

Run `zec verify <archive-path> <expected-sha256>` with a 64-digit hexadecimal digest obtained independently of the file. The CLI streams the file in 64 KiB chunks. A match verifies byte integrity. To check the build itself, follow the [clean rebuild procedure](../../docs/verification.md#rebuild-the-package).

With `--json`, a matching file returns `{"ok":true,"verified":true}`. A mismatch returns `{"error":"SHA-256 mismatch","ok":false}`.

## Exit codes

| Code | Result |
| --- | --- |
| 0 | Check passed |
| 1 | Policy rejected the proposal or the digest differed |
| 2 | Invalid input, argument or file error |

With `--json`, read one object from standard output and require both exit code 0 and `ok: true`. Human-readable errors go to standard error. Treat a timeout, crash or malformed reply as a failure.
