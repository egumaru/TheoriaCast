"""Extract and run both Music release archives for the current OS, using only loopback."""
import argparse
from contextlib import ExitStack
import hashlib
import json
import os
from pathlib import Path
import socket
import sqlite3
import subprocess
import tarfile
import tempfile
import time
import urllib.request
import wave
import zipfile


def free_port():
    with socket.socket() as s:
        s.bind(("127.0.0.1", 0))
        return s.getsockname()[1]


def wait(test, process):
    for _ in range(160):
        if process.poll() is not None:
            raise RuntimeError("Packaged process exited with " + str(process.returncode))
        try:
            if test():
                return
        except OSError:
            pass
        time.sleep(.25)
    raise TimeoutError("Packaged process did not become ready")


def start(stack, path, args, cwd):
    env = dict(os.environ, DOTNET_ROOT=str(cwd/"no-global-dotnet"), DOTNET_MULTILEVEL_LOOKUP="0")
    proc = subprocess.Popen([str(path), *args], cwd=cwd, env=env,
                            stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    def stop():
        if proc.poll() is None:
            proc.terminate()
        try:
            proc.wait(10)
        except subprocess.TimeoutExpired:
            proc.kill()
            proc.wait()
    stack.callback(stop)
    return proc


def verify_vocal_retake(data, request):
    ident = "1234567890abcdef1234567890abcdef"
    folder = data / "fixture"
    folder.mkdir()
    lyrics = "あさ\nゆめ"
    score = ("M:4/4\nL:1/4\nQ:1/4=120\nK:C\n% verse\nV: Vocal\nCDEF|\nV: Ins\nZ|\n"
             "% chorus\nV: Vocal\nGABc|\nV: Ins\nZ|\n% outro\nV: Vocal\nZ|\nV: Ins\nZ|\n")
    with wave.open(str(folder/"master.wav"), "wb") as wav:
        wav.setparams((2, 2, 48000, 0, "NONE", ""))
        wav.writeframes(bytes(6 * 48000 * 4))
    (folder/"score.abc").write_text(score, encoding="utf-8")
    provenance = dict(generation=dict(type="generate_vocal", theme="test", lyrics=lyrics,
                      seconds=6, bpm=120, score_abc=score), actual_seconds=6, materials=["score.abc"],
                      sha256=hashlib.sha256((folder/"master.wav").read_bytes()).hexdigest(),
                      cues=[dict(start=.1, end=1.8, text="あさ"), dict(start=2.65, end=3.8, text="ゆめ")])
    with sqlite3.connect(data/"music.sqlite") as db:
        db.execute("insert into tracks(id,title,folder,origin,status,favorite) values(?,?,?,?,?,0)",
                   (ident, "test", "fixture", json.dumps(provenance), "pending"))
    db.close()
    track = "/tracks/" + ident
    report = json.loads(request(track + "/diagnosis"))
    assert report["parse_status"] == "ok" and report["summary"]["total_capacity"] == 8
    assert "lyric_blocks" not in report
    extended = json.loads(request(track + "/diagnosis?extended=true"))
    blocks = [{k:b[k] for k in ("id","start_bar","end_bar","lyrics")} for b in extended["lyric_blocks"]]
    assert len(blocks) == 2
    blocks[0]["lyrics"] = "あした"
    payload = dict(track_id=ident, input_sha256=extended["meta"]["input_sha256"], blocks=blocks)
    measured = json.loads(request("/composition/diagnose-blocks", payload))
    assert measured[0]["mora_count"] == 3 and len(measured) == 2
    assert json.loads(request("/jobs")) == []
    job = json.loads(request(track + "/section-retake", payload))
    assert [b["lyrics"] for b in job["spec"]["vocal_retake"]["blocks"]] == ["あした", "ゆめ"]
    assert json.loads(request(track))["provenance"]["generation"]["lyrics"] == lyrics


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("release_dir", type=Path)
    args = p.parse_args()
    windows = os.name == "nt"
    target = "win-x64.zip" if windows else "linux-x64.tar.gz"
    sums = {name: checksum for checksum, name in (line.split() for line in
            (args.release_dir/"SHA256SUMS").read_text("ascii").splitlines())}
    with tempfile.TemporaryDirectory(prefix="theoria-release-check-") as tmp, ExitStack() as stack:
        root = Path(tmp)
        apps = {}
        for app in ("Api", "Atelier"):
            project = "TheoriaCast.Music." + app
            archive = args.release_dir / (project + "-" + target)
            with archive.open("rb") as f:
                if hashlib.file_digest(f, "sha256").hexdigest() != sums[archive.name]:
                    raise ValueError("Archive checksum mismatch: " + archive.name)
            folder = root / app
            if windows:
                with zipfile.ZipFile(archive) as z:
                    z.extractall(folder)
            else:
                with tarfile.open(archive, "r:gz") as tar:
                    tar.extractall(folder, filter="data")
            for name in ("README.md", "README.en.md", "LICENSE", "THIRD-PARTY-NOTICES.md",
                         "skills/theoriacast-music/SKILL.md", "skills/theoriacast-music/references/ja.md"):
                assert (folder/name).stat().st_size > 0, name
            assert len(list((folder/"licenses").glob("*/THIRD-PARTY-NOTICES.TXT"))) >= 2
            for guide in ("vocal-diagnosis.md", "vocal-retakes.md", "vocal-lyric-blocks.png"):
                assert (folder/"api-guide"/guide).is_file(), guide
            if app == "Api":
                notice = folder/"licenses/Lucene.Net.Analysis.Kuromoji/Kuromoji-IPADIC-NOTICE.txt"
                assert "ICOT" in notice.read_text("utf-8")
            deps = json.loads((folder/(project+".deps.json")).read_bytes())
            assert project+"/0.2.5" in deps["libraries"]
            apps[app] = folder / (project + (".exe" if windows else ""))
        descriptor = root/"connection.json"
        api_port = free_port()
        api = start(stack, apps["Api"], ["--urls", "http://127.0.0.1:" + str(api_port),
                    "--connection-file", str(descriptor), "--Music:Data", str(root/"data"),
                    "--Music:Capabilities:B:0", "retake_section"], root)
        wait(lambda: descriptor.is_file() and descriptor.stat().st_size > 0, api)
        gui_port = free_port()
        gui = start(stack, apps["Atelier"], ["--port", str(gui_port), "--profile", str(root/"profile"),
                    "--import", str(descriptor)], root)
        opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))
        def get(path, payload=None):
            body = None if payload is None else json.dumps(payload).encode()
            req = urllib.request.Request("http://localhost:" + str(gui_port) + path, data=body,
                                         headers={"Content-Type":"application/json"})
            with opener.open(req, timeout=20) as response:
                return response.read()
        wait(lambda: json.loads(get("/atelier/servers"))["selected"], gui)
        assert b"TheoriaCast.Music.Atelier" in get("/")
        assert json.loads(get("/jobs")) == []
        assert len(json.loads(get("/nodes"))) == 2
        assert json.loads(get("/version"))["version"] == "0.2.5"
        verify_vocal_retake(root/"data", get)
        print(target + ": checksums, licenses, version, startup, diagnosis, block measurement and retake passed")


if __name__ == "__main__":
    main()
