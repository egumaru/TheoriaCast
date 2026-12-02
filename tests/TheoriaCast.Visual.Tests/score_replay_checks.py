"""Exercise persisted scores written by renderers 1 and 2 on an isolated test shelf."""
import json
from hashlib import sha256
from pathlib import Path

from verify_karaoke import finish


def legacy_outputs(server, source, audio):
    jobs = server.directory / "karaoke/jobs"
    result = {}
    for version in (1, 2):
        created = server.mcp("submit_karaoke", request={
            "mode": "score", "input": dict(source, audio=audio),
            "style": {"width": 640, "height": 360}
        })
        job = finish(server, created["id"])
        recipe_file = jobs / job["id"] / "recipe.json"
        recipe = json.loads(recipe_file.read_bytes())
        # The archived wire format predates both page and scoreDesign.
        recipe["engine"] = f"theoriacast-karaoke-ass/{version}"
        recipe["style"].pop("scoreDesign", None)
        recipe["style"].pop("page", None)
        recipe_file.write_text(json.dumps(recipe), encoding="utf-8")
        replay = finish(server, server.mcp("replay_karaoke", id=job["id"])["id"])
        directory = jobs / replay["id"]
        result[str(version)] = {
            "ass": sha256((directory / "render.ass").read_text("utf-8").encode()).hexdigest(),
            "mp4": sha256((directory / "result.mp4").read_bytes()).hexdigest()
        }
        assert result[str(version)]["mp4"] == replay["videoSha256"]
    return {"ffmpeg": recipe["ffmpegSha256"], "font": recipe["fontSha256"], "versions": result}


def compare_render_hash(label, actual_hash, expected_hash, ffmpeg, font, baseline):
    differences = []
    for name, actual in (("ffmpeg", ffmpeg), ("font", font)):
        if actual != baseline[name]:
            differences.append(f"{name}: expected {baseline[name]}, found {actual}")
    if differences:
        print(f"SKIP {label} SHA-256 comparison ({'; '.join(differences)})", flush=True)
        return
    assert actual_hash == expected_hash, (label, actual_hash, expected_hash)


def check_legacy(server, source, audio):
    expected = json.loads(Path(__file__).with_name("score-replay-baseline.json").read_bytes())
    actual = legacy_outputs(server, source, audio)
    for version, output in actual["versions"].items():
        assert output["ass"] == expected["versions"][version]["ass"], (version, output)
        compare_render_hash(f"legacy /{version} MP4", output["mp4"], expected["versions"][version]["mp4"],
                            actual["ffmpeg"], actual["font"], expected)
    print("Legacy score replay:", actual, flush=True)


def check_previous_sheet(server, job, design):
    """Replay the old sheet recipe against the published c1d06b4 PNG for that design."""
    baseline = json.loads(Path(__file__).with_name("score-replay-baseline.json").read_bytes())
    path = server.directory / "karaoke/jobs" / job["id"] / "recipe.json"
    recipe = json.loads(path.read_bytes())
    recipe["engine"] = "theoriacast-karaoke-ass/3"
    path.write_text(json.dumps(recipe), encoding="utf-8")
    replay = finish(server, server.mcp("replay_karaoke", id=job["id"])["id"])
    compare_render_hash(f"legacy /3 {design} PNG", replay["videoSha256"], baseline["sheetsV3"][design],
                        recipe["ffmpegSha256"], recipe["fontSha256"], baseline)
