"""Build the source-only Vault distribution from the committed dev tree."""
import argparse
import os
from pathlib import Path
import subprocess
import tempfile
import zipfile

ROOT = Path(__file__).resolve().parents[2]
PATHS = ("LICENSE", "global.json", "Directory.Build.props", "Directory.Build.targets", "NuGet.Config",
         "src/TheoriaCast.Vault/", "src/TheoriaCast.Vault.Mcp/", "tests/TheoriaCast.Vault.Tests/",
         "docs/vault/", "skills/")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=Path)
    args = parser.parse_args()
    commit = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=ROOT, text=True).strip()
    names = subprocess.check_output(["git", "ls-tree", "-rz", "--name-only", commit, "--", *PATHS],
                                    cwd=ROOT).decode().strip(chr(0)).split(chr(0))
    if not all(any(n.startswith(path) for n in names) for path in PATHS):
        raise ValueError("Incomplete Vault tree")
    if any(Path(n).suffix.lower() not in {".cs", ".csproj", ".json", ".props", ".targets", ".md", ".py", ".config", ""}
           or Path(n).stem in {"RemasterAudio", "RemasterDynamics", "RemasterPcm", "RemasterSettings"} for n in names):
        raise ValueError("Unexpected files in Vault tree")
    with tempfile.TemporaryDirectory(dir=args.output.parent) as staging:
        package = Path(staging) / "Vault.zip"
        with zipfile.ZipFile(package, "x", zipfile.ZIP_DEFLATED) as archive:
            for name in names:
                data = subprocess.check_output(["git", "show", commit + ":" + name], cwd=ROOT)
                if name.endswith(".csproj") and b"TheoriaCast.Music" in data:
                    raise ValueError("Vault must remain independent of Music")
                archive.writestr(name, data)
        # Windows rename refuses existing targets even on non-NTFS drives.
        if os.name == "nt":
            package.rename(args.output)
        else:
            os.link(package, args.output)


if __name__ == "__main__":
    main()
