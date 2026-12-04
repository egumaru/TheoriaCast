"""Compare a Studio migration run against the sealed Stage 1 reference, case by case."""
import argparse
import hashlib
import json
from pathlib import Path

FIXTURES = Path(__file__).resolve().parent / "reference"


def read(path):
    return json.loads(Path(path).read_text(encoding="utf-8-sig"))


def passed_cases(log):
    lines = Path(log).read_text(encoding="utf-8-sig").splitlines()
    if any(line.startswith("FAIL ") for line in lines):
        raise ValueError(f"A test failed in {log}")
    return [line.removeprefix("PASS ") for line in lines if line.startswith("PASS ")]


def case_ids(names):
    if len(names) != len(set(names)):
        raise ValueError("Duplicate test case name")
    return sorted(hashlib.sha256(name.encode("utf-8")).hexdigest() for name in names)


def compare(actual, expected, subject):
    if json.dumps(actual, sort_keys=True, ensure_ascii=False) != json.dumps(expected, sort_keys=True, ensure_ascii=False):
        raise ValueError(f"{subject} differs from the reference")


def check_schemas(actual, expected):
    def index(data):
        rows = data["tools"]
        result = {row["name"]: row["inputSchema"] for row in rows}
        if len(rows) != len(result):
            raise ValueError("Duplicate MCP tool name")
        return result
    observed, frozen = index(actual), index(expected)
    compare(sorted(observed), sorted(frozen), "MCP tool names")
    for name, schema in frozen.items():
        compare(observed[name], schema, f"MCP {name} inputSchema")
    compare(actual["scene_get"], "empty scene", "scene_get")
    compare(actual["protocolVersion"], expected["protocolVersion"], "MCP protocol version")


def main():
    p = argparse.ArgumentParser(description=__doc__)
    for name in ("core", "assistant", "first-run", "mcp", "preset", "reopened-preset"):
        p.add_argument("--" + name, type=Path, required=True)
    args = p.parse_args()
    expected = read(FIXTURES / "case-ids.json")
    for suite, log in (("core", args.core), ("assistant", args.assistant)):
        compare(case_ids(passed_cases(log)), expected[suite], suite)
    first = read(args.first_run)
    if not first["processes_stopped"] or not all(c["passed"] for c in first["checks"]):
        raise ValueError("First-run processes or checks did not complete")
    compare(case_ids([c["name"] for c in first["checks"]]), expected["first-run"], "first run")
    check_schemas(read(args.mcp), read(FIXTURES / "mcp.json"))
    for path in (args.preset, args.reopened_preset):
        compare(read(path), read(FIXTURES / "saved-blue.json"), "exported/reopened preset")
    print("Verified 199 Core, 61 Assistant, 15 first-run cases, 30 MCP schemas and both preset reads.")


if __name__ == "__main__":
    main()
