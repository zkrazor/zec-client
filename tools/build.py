"""Build the complete Windows preview with no proof toolchain or wallet data."""
import argparse
import os
from pathlib import Path
import subprocess as sp
import tempfile

import check
import desktop


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--tools", action="store_true", help="build only the offline developer CLI")
    args = parser.parse_args()
    root = check.ROOT
    os.chdir(root)
    # Fetch only versions pinned by the workspace lockfiles before going offline.
    for folder in ([root / "testnet"] if args.tools else [root, root / "testnet"]):
        sp.run(["cargo", "fetch", "--locked"], cwd=folder, check=True)
    if not args.tools:
        sp.run(["cargo", "fetch", "--locked", "--target", "x86_64-pc-windows-msvc"],
               cwd=root / "transport", check=True)
        sp.run(["dotnet", "restore", "--locked-mode", "-p:NuGetAudit=true"], cwd="checkout", check=True)
    check.configure()
    target = root / "target"
    os.environ["CARGO_TARGET_DIR"] = str(target)
    if args.tools:
        import commands
        exe = commands.build(root, target, target / "ZecTools")
        commands.smoke(exe)
        print("Ready: target/ZecTools/zec.exe")
        return
    lab = check.build_cli(target)
    check.build_testnet(root, target)
    check.build_route(root, target)
    with tempfile.TemporaryDirectory(dir=target) as tmp:
        package = Path(tmp) / "ZecClient"
        desktop.build(lab, package)
        out = target / "ZecClient"
        old = Path(tmp) / "ZecClient-old"
        if out.exists():
            out.rename(old)
        try:
            package.rename(out)
        except Exception:
            if old.exists() and not out.exists():
                old.rename(out)
            raise
    print("Ready: target/ZecClient/ZecClient.exe")


if __name__ == "__main__":
    main()
