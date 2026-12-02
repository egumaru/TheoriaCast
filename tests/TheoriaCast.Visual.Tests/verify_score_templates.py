"""Render, download and replay the three score designs through the public MCP."""
import argparse
from base64 import b64decode
from hashlib import sha256
from pathlib import Path
from tempfile import TemporaryDirectory
import re
import wave

from verify_karaoke import Server, download, finish, stage_audio
from PIL import Image
from score_replay_checks import check_legacy, check_previous_sheet


def check_invalid(server, source, staged):
    correct = {"template": "paper"}
    cases = [
        ("score-image", source, {"page": 2}),
        ("score-image", {k:v for k,v in source.items() if k != "bpm"}, {}),
        ("score-image", dict(source, audio=staged), {}),
        ("score-image", dict(source, notes=[]), {}),
        ("score-image", source, {"scoreDesign": dict(correct, notes="red")}),
        ("score-image", source, {"scoreDesign": {"template":"missing"}}),
        ("score-image", source, {"scoreDesign": dict(correct, version=2)}),
        ("bars", dict(source, audio=staged), {"scoreDesign":correct}),
        ("lyrics", dict(source, audio=staged), {"scoreDesign":correct}),
    ]
    for mode, inputs, style in cases:
        server.post("/karaoke/jobs", {"mode":mode, "input":inputs, "style":style}, status=400)


def check_downbeats(scene_path):
    scene = scene_path.read_text("utf-8")
    assert "BPM 120" in scene and "4/4" in scene
    # Inspect the actual ASS events consumed by FFmpeg. Each row has four measures,
    # with three events for noteheads per measure in practice_sheet().
    line_pattern = r"\\pos\((\d+),\d+\).*?\}m 0 0 l 1 0 1 (\d+) 0 \d+$"
    head_pattern = r"\\pos\((\d+),\d+\).*?\}m -(\d+) 0 b "
    lines = [int(x) for x,h in re.findall(line_pattern, scene, re.MULTILINE) if int(h)>1]
    heads = [(int(x),int(r)) for x,r in re.findall(head_pattern, scene)]
    assert len(lines)==20 and len(heads)==48, (lines, heads)
    for row in range(4):
        for bar in range(4):
            left, right = lines[row*5+bar:row*5+bar+2]
            start = (row*4+bar)*3
            for x, radius in heads[start:start+3]:
                assert left < x-3*radius and x+radius < right, (row,bar,x,radius,left,right)


def practice_sheet():
    motif = [60, 64, 67, 69, 67, 64, 62, 60]
    notes = []
    for bar in range(16):
        offset = bar % 4
        for beat, length in [(0, .5), (.5, .5), (1, 1)]:
            pitch = motif[(bar + round(beat * 2)) % len(motif)] + offset
            notes.append({"start": bar * 2 + beat, "duration": length, "midi": pitch})
    lines = ["かぜのなかを", "ひかりをたどって", "うたをかさねて", "あしたのまちへ"]
    return {"title": "朝の練習曲", "bpm": 120, "notes": notes,
            "lyrics": [{"start": row * 8, "end": row * 8 + 7, "text": line}
                       for row, line in enumerate(lines)]}


def verify(args, folder):
    server = Server("api", folder, ["--Visual:KaraokeFFmpeg", str(args.ffmpeg.resolve()),
                    "--Visual:KaraokeFont", str(args.font.resolve())], "Release")
    try:
        server.initialize_mcp()
        audio = folder / "practice.wav"
        with wave.open(str(audio), "wb") as f:
            f.setparams((1, 2, 16000, 0, "NONE", "")); f.writeframes(bytes(3 * 32000))
        staged = stage_audio(server, audio)
        notes = [{"start":i*.5,"duration":.45,"midi":m} for i,m in enumerate([60,64,67,72,67,64])]
        source = {"title":"Practice", "notes":notes, "bpm":120, "lyrics":[{"start":0,"end":2.8,"text":"Practice"}]}
        check_invalid(server, source, staged)
        check_legacy(server, source, staged)
        colors = {"paper":"#FFFEF8","night":"#121C2C","craft":"#F6EDD9"}
        for mode in ("score-image","score"):
            hashes=set()
            for template,color in colors.items():
                style={"scoreDesign":{"template":template}, "width":640,"height":360}
                inputs = practice_sheet() if mode == "score-image" else dict(source, audio=staged)
                request = {"mode": mode, "input": inputs, "style": style}
                out=server.mcp("render_score", request=request, waitSeconds=60)
                job=finish(server,out["job"]["id"])
                recipe=out["recipe"]
                assert recipe["style"]["background"]==color and recipe["style"]["scoreDesign"]["version"]==1
                path=folder/(template+(".png" if mode=="score-image" else ".mp4"))
                download(server,job,path)
                if mode=="score-image":
                    assert b64decode(out["image"]["bytes"])==path.read_bytes()
                    check_downbeats(server.directory/"karaoke/jobs"/job["id"]/"render.ass")
                    with Image.open(path) as im:
                        assert im.size==(640,360) and im.format=="PNG"
                        rgb=im.convert("RGB");bg=rgb.getpixel((0,0))
                        expected=bytes.fromhex(color[1:])
                        assert max(abs(a-b) for a,b in zip(bg,expected))<=5
                        assert sum(max(abs(a-b) for a,b in zip(px,bg))>35 for px in rgb.get_flattened_data())>500
                    if args.samples:(args.samples/(template+".png")).write_bytes(path.read_bytes())
                again=finish(server,server.mcp("replay_karaoke",id=job["id"])["id"])
                assert again["videoSha256"]==sha256(path.read_bytes()).hexdigest()==job["videoSha256"]
                print(mode, template, job["videoSha256"], flush=True)
                if mode == "score-image":
                    check_previous_sheet(server, job, template)
                hashes.add(job["videoSha256"])
            assert len(hashes)==3
        custom={"template":"paper","notes":"#FF1111","notehead":"round","border":"rails"}
        request={"mode":"score-image","style":{"page":2,"scoreDesign":custom,"width":640,"height":360},
                 "input":dict(source,notes=[*notes,{"start":33,"duration":.5,"midi":72}])}
        result=server.mcp("render_score",request=request)
        job=finish(server,result["job"]["id"])
        design=result["recipe"]["style"]
        assert design["scoreDesign"]["border"]=="rails" and design["notes"]=="#FF1111" and design["page"]==2
        assert finish(server,server.mcp("replay_karaoke",id=job["id"])["id"])["videoSha256"]==job["videoSha256"]
        full=server.mcp("render_score", request={"mode":"score-image","input":practice_sheet(),
                    "style":{"width":1920,"height":1080}},waitSeconds=0)
        full_job = finish(server, full["job"]["id"])
        check_downbeats(server.directory/"karaoke/jobs"/full_job["id"]/"render.ass")
        print("PASS: six template outputs, seven identical replays, PNG pixels, page 2 and style overrides.",flush=True)
    finally:
        server.stop()


if __name__=="__main__":
    parser=argparse.ArgumentParser()
    parser.add_argument("--ffmpeg",type=Path,required=True);parser.add_argument("--font",type=Path,required=True)
    parser.add_argument("--samples",type=Path)
    args=parser.parse_args()
    if args.samples:args.samples.mkdir(parents=True,exist_ok=True)
    with TemporaryDirectory() as temp:verify(args,Path(temp))
