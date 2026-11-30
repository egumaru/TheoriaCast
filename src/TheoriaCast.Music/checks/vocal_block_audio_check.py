"""Check moving an isolated vocal between bars against known accompaniment samples."""
import argparse
import sys
import tempfile
from pathlib import Path
from unittest.mock import patch

import numpy as np
import soundfile as sf

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "worker"))
import vocal_block_retake as retake
from render import media


def check(ffmpeg, folder):
    rate = 48000
    samples = np.arange(5 * rate) / rate
    backing = .10 * np.column_stack([np.sin(2*np.pi*f*samples) for f in (80, 100)])
    def vocal(t, hz):
        return np.repeat((.085 * np.sin(2*np.pi*hz*t))[:, None], 2, axis=1)
    old = vocal(samples, 330)
    old[(samples < 1) | (samples >= 2)] = 0
    master = folder / "parent.wav"
    sf.write(master, backing + old, rate, subtype="PCM_24")
    parent, _ = sf.read(master, always_2d=True)
    score = "M:4/4\nL:1/4\nQ:1/4=240\nK:C\n% verse\nV: Vocal\nc4|\nV: Ins\nZ|\n"
    block = dict(id="verse_1:2-2", original_start_bar=2, original_end_bar=2, start_bar=3,
                 end_bar=3, lyrics="あさ", score_abc=score)
    layout = [dict(start_bar=3, end_bar=3, line_indices=[0], lyrics="あさ")]
    spec = dict(theme="test", lyrics="あさ", score_abc=score, source="parent",
                vocal_retake=dict(blocks=[block], bar_seconds=1, parent_sha256=retake.digest(master), layout=layout))
    def separate(cfg, ff, path, dst, sr, encode):
        # Only the parent needs separation. The generated signal is an isolated voice.
        assert sr == rate and path.name == "source-0.wav" and sf.info(path).frames == rate*3
        return old[rate//2:rate*7//2], {"fixture": "known vocal stem"}
    def generate(cfg, child, ff, filename, dst, seed):
        assert child["lyrics"] == "あさ" and child["score_abc"] == score
        sf.write(filename, vocal(samples[:rate], 440), rate, subtype="FLOAT")
        return {"output_role": "isolated_vocal"}, [], dict(model="fixture", revision="1", arguments={})
    new = folder / "new.wav"
    def transcribe(cfg, ff, path):
        assert path == new and path.exists()
        return [dict(start=2.05, end=2.95, text="あさ")]
    with patch.object(retake, "separate", separate):
        info, cues = retake.record({"model":"YuE2"}, spec, ffmpeg, new, folder, 42, generate, media,
                                   lambda *_:(master, {}, None), transcribe)
    rendered, _ = sf.read(new, always_2d=True)
    assert info["retake_review"]["state"] == "pending" and info["vocal_layout"] == layout
    assert cues[0]["text"] == "あさ" and info["singing_check"]["attempts"][0]["segments"][0]["start"] == 2.05
    assert np.array_equal(rendered[:rate], parent[:rate]) and np.array_equal(rendered[rate*3:], parent[rate*3:])
    inside = slice(rate+2000, 2*rate-2000)
    assert np.max(np.abs(rendered[inside] - backing[inside])) < 3e-7
    inside = slice(2*rate+2000, 3*rate-2000)
    mixed_voice = rendered[inside] - backing[inside]
    assert np.sqrt(np.mean(mixed_voice**2)) > .04
    # A mono donor leaves the original stereo backing difference intact.
    assert np.max(np.abs(mixed_voice[:,0] - mixed_voice[:,1])) < 4e-7
    print("PASS: moved vocal, restored backing, outside PCM, isolated input, saved layout and fresh audit")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--ffmpeg", default="ffmpeg")
    args = parser.parse_args()
    with tempfile.TemporaryDirectory() as tmp:
        check(args.ffmpeg, Path(tmp))
