"""Exercise default/extended take diagnosis on an isolated shelf, optionally replaying archived inputs."""
import argparse
from contextlib import closing
import hashlib
import json
from pathlib import Path
import shutil
import sqlite3
import tempfile
import urllib.request
import wave

from provider_check import service, wait_for


def fingerprint(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest(), path.stat().st_mtime_ns


def snapshot(data):
    with closing(sqlite3.connect(data / "music.sqlite")) as db:
        tables = {t: db.execute(f"select * from {t} order by rowid").fetchall()
                  for t in ("jobs", "tracks", "works", "consultations", "revisions")}
    files = {p.relative_to(data): fingerprint(p) for p in (data / "tracks").rglob("*") if p.is_file()}
    return tables, files


def seed(data, row):
    track, job = row["track"], row["job"]
    ident = track["id"]
    assert ident.isalnum() and job["id"] == ident
    folder = data / "tracks" / ident
    folder.mkdir(parents=True)
    if row.get("score") is not None:
        (folder / "score.abc").write_bytes(row["score"].encode("utf-8"))
    if row.get("generation") is not None:
        (folder / "generation.json").write_text(json.dumps(row["generation"]), encoding="utf-8")
    if row.get("master"):
        shutil.copyfile(row["master"], folder / "master.wav")
    with closing(sqlite3.connect(data / "music.sqlite")) as db, db:
        db.execute("insert into jobs(id,spec,state,created,priority,role) values(?,?,?,?,?,?)",
                   (ident, json.dumps(job["spec"]), "done", job.get("created_at", ""), 0, "A"))
        db.execute("insert into tracks(id,title,folder,origin,status,favorite) values(?,?,?,?,?,?)",
                   (ident, track["title"], str(folder.relative_to(data)), json.dumps(track["provenance"]),
                    track["status"], track["favorite"]))
        if track["status"] == "adopted":
            db.execute("insert into works(name,track) values(?,?)", (ident, ident))


def fixture(folder, material):
    score = "M:4/4\nL:1/4\nQ:1/4=120\nK:C\n% intro\nV: Vocal\nCDEF|\nV: Ins\nZ|\n"
    spec = dict(type="generate_vocal", lyrics="でも夢を見る", seconds=2, score_abc=score)
    audio = folder / "fixture.wav"
    with wave.open(str(audio), "wb") as out:
        out.setparams((1, 2, 8000, 0, "NONE", ""))
        out.writeframes(bytes(32000))
    ident = "fixture" if material else "fallback"
    origin = dict(generation=spec, actual_seconds=2, params=dict(requested_model_seconds=9),
                  singing_check=dict(passed=False, attempts=[dict(transcript="ゆめ")]))
    return dict(label=ident, track=dict(id=ident, title=ident, status="adopted", favorite=True, provenance=origin),
                job=dict(id=ident, spec=spec), master=str(audio), score=score if material else None,
                generation=dict(take=dict(arguments=dict(style="Japanese vocals, approximately 9 seconds, clean ending"))))


def verify(dotnet, dll, rows):
    with tempfile.TemporaryDirectory() as tmp:
        folder = Path(tmp)
        data, descriptor = folder / "data", folder / "connection.json"
        with service(dotnet, dll, ["--urls", "http://127.0.0.1:0", "--Music:Data", str(data),
                                  "--connection-file", str(descriptor)], folder) as api:
            wait_for(descriptor.exists, api)
            connection = json.loads(descriptor.read_text("utf-8-sig"))

            def request(path, body=None):
                req = urllib.request.Request(connection["api_url"].rstrip("/") + path,
                    None if body is None else json.dumps(body).encode(),
                    {"Authorization": "Bearer " + connection["token"], "Content-Type": "application/json"})
                with urllib.request.urlopen(req, timeout=90) as response:
                    return json.load(response)

            all_rows = [fixture(folder, True), fixture(folder, False), *rows]
            for row in all_rows:
                seed(data, row)
            before = snapshot(data)
            results = []
            for row in all_rows:
                ident = row["track"]["id"]
                path = "/tracks/" + ident + "/diagnosis"
                core, extra = request(path), request(path + "?extended=true")
                assert core["meta"]["track_id"] == ident and core["meta"]["mode"] == "post_generation_take"
                assert core["audit_findings"] is None and core["vocal_bleeds"] == core["explanatory_flags"] == []
                assert "markers" not in core and "lyric_blocks" not in core
                for section in core["sections"]:
                    assert section["audit_findings"] is None and section["explanatory_flags"] == []
                    assert all(p["audit_findings"] is None for p in section["phrases"])
                if row["label"] in ("fixture", "fallback"):
                    source = "materials/score.abc" if row["score"] else "job.spec.score_abc"
                    assert core["meta"]["score_source"] == source and core["summary"]["conflicts"] == []
                    assert core["summary"]["worker_requested_model_seconds"] == 9
                    assert extra["vocal_bleeds"] and extra["explanatory_flags"] and extra["audit_findings"]
                    override = request("/composition/diagnose", dict(track_id=ident, score_abc="bad"))
                    assert override["meta"]["score_source"] == "provided" and override["parse_status"] == "unparseable"
                else:
                    results.append((row["label"], core, extra))
            assert snapshot(data) == before, "Diagnosis changed shelf data, review state, audio or materials"
            return results


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dotnet", required=True)
    parser.add_argument("--api-dll", type=Path, required=True)
    parser.add_argument("--rows", type=Path, help="Private JSON array of archived track, job, generation and score inputs")
    parser.add_argument("--output", type=Path, help="Private JSON results, including lyrics")
    args = parser.parse_args()
    results = verify(args.dotnet, args.api_dll.resolve(), json.loads(args.rows.read_bytes()) if args.rows else [])
    if args.output:
        args.output.write_text(json.dumps(results, ensure_ascii=False), encoding="utf-8")
    print(f"PASS: take routes, explicit extensions, source precedence, read-only DB and file hashes; {len(results)} archived takes")
