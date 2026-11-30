"""Retake selected bar ranges while retaining the parent master outside their vocal layer."""
import hashlib
import json
import math
import os
from pathlib import Path
import re
import subprocess
import sys
from tempfile import TemporaryDirectory

import numpy as np
import soundfile as sf

from singing import audit, lyric_cues, prepare


def digest(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def lufs(ff, path):
    run = subprocess.run([ff, "-nostdin", "-i", str(path), "-af", "loudnorm=print_format=json",
                          "-f", "null", "-"], capture_output=True, check=True)
    match = re.search(rb'"input_i"\s*:\s*"([^"]+)"', run.stderr)
    return float(match[1]) if match else float("-inf")


def crossfade(size, rate):
    ramp = min(round(rate * .025), size // 2)
    weights = np.ones((size, 1))
    if ramp:
        weights[:ramp, 0] = np.linspace(0, 1, ramp, endpoint=False)
        weights[-ramp:, 0] = weights[:ramp, 0][::-1]
    return weights


def separate(config, ff, source, folder, rate, media):
    folder.mkdir()
    weights = config.get("stem_weights") or os.environ.get("THEORIA_STEM_WEIGHTS")
    if not weights:
        raise ValueError("Set stem_weights to the installed htdemucs checkpoint.")
    python = config.get("stem_python") or sys.executable
    script = Path(__file__).with_name("separate_stems.py")
    run = subprocess.run([python, str(script), weights, str(source), str(folder), "--device",
                          config.get("stem_device","cpu")], capture_output=True, text=True, check=True)
    receipt = json.loads(run.stdout.strip().splitlines()[-1])
    receipt.update(checkpoint_sha256=digest(Path(weights)), input_sha256=digest(source))
    aligned = folder / "aligned.wav"
    media(ff,[folder/"vocals.wav"],["-ar",str(rate),"-ac","2","-c:a","pcm_f32le"],aligned)
    vocals, _ = sf.read(aligned, always_2d=True)
    return vocals, receipt


def fit(ff, media, source, destination, rate, count):
    ratio=sf.info(source).duration/(count/rate)
    if not math.isfinite(ratio) or ratio<=0:
        raise ValueError("Empty generated vocal.")
    tempo=ratio
    filters=[]
    while tempo>2:
        filters.append("atempo=2");tempo/=2
    while tempo<.5:
        filters.append("atempo=0.5");tempo*=2
    filters.extend([f"atempo={tempo:.12g}",f"aresample={rate}","apad",f"atrim=end_sample={count}"])
    media(ff,[source],["-af",",".join(filters),"-ac","2","-c:a","pcm_f32le"],destination)
    return ratio


def record(config, spec, ff, master, folder, seed, generate, media, get_input, transcribe):
    from pykakasi import kakasi
    plan=spec["vocal_retake"]
    parent_path,parent,_=get_input(config,spec["source"],0)
    if digest(parent_path)!=plan["parent_sha256"]:
        raise ValueError("Parent master changed.")
    model_name=" ".join(str(config.get(k,"")) for k in ("model","generator_module")).lower()
    if "yue" not in model_name and "yue2" not in str(config.get("weights","")).lower():
        raise ValueError("Block retakes require a YuE2 vocal worker.")
    audio,rate=sf.read(parent_path,dtype="float64",always_2d=True)
    if audio.shape[1]!=2:raise ValueError("Expected stereo master.")
    output=audio.copy()
    preview=audio.copy()
    params=[]; issues=[]
    block_seconds=plan["bar_seconds"]
    def window(first,last):
        a,b=round((first-1)*block_seconds*rate),round(last*block_seconds*rate)
        if not 0<=a<b<=len(audio):raise ValueError("Bars exceed the source master.")
        return a,b
    # Compute old and new masks once. Moved blocks must not leave the old vocal behind.
    ranges=sorted({window(b[first],b[last]) for b in plan["blocks"] for first,last in (
        ("original_start_bar","original_end_bar"),("start_bar","end_bar"))})
    merged=[]
    for a,b in ranges:
        if merged and a<=merged[-1][1]:merged[-1]=(merged[-1][0],max(b,merged[-1][1]))
        else:merged.append((a,b))
    pad=round(rate*.5)
    with TemporaryDirectory() as tmp:
        work=Path(tmp)
        base_stems=[]
        for index,(a,b) in enumerate(merged):
            left,right=max(0,a-pad),min(len(audio),b+pad)
            source=work/f"source-{index}.wav";sf.write(source,audio[left:right],rate,subtype="FLOAT")
            voice,receipt=separate(config,ff,source,work/f"base-{index}",rate,media)
            cropped=voice[a-left:b-left]
            if len(cropped)!=b-a:raise ValueError("Source separation lost alignment.")
            base_stems.append((a,b,cropped))
            preview[a:b]-=crossfade(b-a,rate)*cropped
            params.append(dict(stage="base_separation",frames=[a,b],context_frames=[left,right],separation=receipt))
        for index,block in enumerate(plan["blocks"]):
            a,b=window(block["start_bar"],block["end_bar"])
            if not block["lyrics"]:continue
            part=work/f"block-{index}";part.mkdir()
            child=dict(spec,type="generate_vocal",lyrics=block["lyrics"],score_abc=block["score_abc"],
                       seconds=max(5,math.ceil((b-a)/rate)),source=None,vocal_retake=None,shorts=False,replay=None)
            child_seed=(seed+index)%2147483647
            sample=part/"generated.wav"
            meta,child_cues,take=generate(config,child,ff,sample,part,child_seed)
            signal,source_rate=sf.read(sample,always_2d=True)
            if len(signal)<2:raise ValueError("Empty block output.")
            isolation={"role":meta.get("output_role","mixed")}
            source_duration=len(signal)/source_rate
            sung_lines=prepare(child,{})[2]
            cue_bounds=(0,len(signal))
            if child_cues and [r["text"] for r in child_cues]==sung_lines and all(
                0<=r["start"]<r["end"]<=source_duration+.01 for r in child_cues) and all(
                a["end"]<=b["start"] for a,b in zip(child_cues,child_cues[1:])):
                cue_bounds=(max(0,round((child_cues[0]["start"]-.12)*source_rate)),
                            min(len(signal),round((child_cues[-1]["end"]+.18)*source_rate)))
            cut_start,cut_end=cue_bounds
            if isolation["role"]=="isolated_vocal":
                donor=part/"isolated.wav"
                sf.write(donor,signal[cut_start:cut_end],source_rate,subtype="FLOAT")
            else:
                # Preserve model context at both ends of the separation window.
                left=max(0,cut_start-round(source_rate*.5));right=min(len(signal),cut_end+round(source_rate*.5))
                padding=min(right-left-1,round(source_rate*.5))
                context=part/"context.wav"
                sf.write(context,np.pad(signal[left:right],((padding,padding),(0,0)),mode="reflect"),source_rate,subtype="FLOAT")
                extracted,receipt=separate(config,ff,context,part/"stems",source_rate,media)
                start=padding+cut_start-left
                voice=extracted[start:start+cut_end-cut_start]
                segment=signal[cut_start:cut_end]
                if len(voice)!=len(segment):raise ValueError("Donor separation lost alignment.")
                residual=segment-voice if segment.shape==voice.shape else np.repeat(segment,2,axis=1)-voice
                isolation.update(receipt=receipt,padding_frames=padding,source_context=[left,right],vocal_rms=float(np.sqrt(np.mean(voice**2))),
                                 backing_rms=float(np.sqrt(np.mean(residual**2))))
                coherence=abs(float(np.mean(voice*residual)))/max(1e-12,isolation["vocal_rms"]*isolation["backing_rms"])
                isolation["vocal_backing_correlation"]=coherence
                if coherence>.65 or isolation["vocal_rms"]<.0003 or isolation["vocal_rms"]<.04*isolation["backing_rms"]:
                    issues.append(block["id"]+" · vocal isolation needs listening")
                donor=part/"isolated.wav";sf.write(donor,voice,source_rate,subtype="FLOAT")
            fitted=part/"fitted.wav";ratio=fit(ff,media,donor,fitted,rate,b-a)
            old_a,old_b=window(block["original_start_bar"],block["original_end_bar"])
            base=next(v[old_a-left:old_b-left] for left,right,v in base_stems if left<=old_a and right>=old_b)
            ref=part/"reference.wav";sf.write(ref,base,rate,subtype="FLOAT")
            ref_lufs,new_lufs=lufs(ff,ref),lufs(ff,fitted)
            db=ref_lufs-new_lufs if math.isfinite(ref_lufs) and math.isfinite(new_lufs) else None
            if db is None or abs(db)>12 or not .65<=ratio<=1.55:
                issues.append(block["id"]+" · check loudness or timing")
            gain=10**(max(-12,min(12,db or 0))/20)
            voice,_=sf.read(fitted,always_2d=True)
            preview[a:b]+=crossfade(b-a,rate)*gain*voice
            params.append(dict(stage="block_vocal",block=block,model=take["model"],revision=take["revision"],
                seed=child_seed,generation=take["arguments"],generated_sha256=digest(sample),vocal_sha256=digest(donor),
                isolation=isolation,source_vocal_frames=[cut_start,cut_end],stretch_ratio=ratio,gain=gain,crossfade_ms=25,
                reference_lufs=ref_lufs if math.isfinite(ref_lufs) else None,vocal_lufs=new_lufs if math.isfinite(new_lufs) else None))
        if not np.isfinite(preview).all():raise ValueError("Invalid separation output.")
        if any(np.max(np.abs(preview[a:b]))>=1 for a,b in merged):issues.append("Check mix peaks")
        if issues:
            sf.write(folder/"retake-audition.wav",np.clip(preview,-1,1),rate,subtype=sf.info(parent_path).subtype)
        else:
            output=preview
        sf.write(master,output,rate,subtype=sf.info(parent_path).subtype)
    actual=dict(spec)
    if issues:
        actual["lyrics"]=parent.get("lyrics") or parent.get("generation",{}).get("lyrics","")
        actual["score_abc"]=plan.get("parent_score") or parent.get("generation",{}).get("score_abc")
    if actual.get("score_abc"):(folder/"score.abc").write_text(actual["score_abc"],encoding="utf8")
    if actual["lyrics"]:(folder/"lyrics.txt").write_text(actual["lyrics"],encoding="utf8")
    converter=kakasi()
    rows=transcribe(config,ff,master)
    sheet,readings,lines=prepare(actual,{}) if actual["lyrics"].strip() else ("",{},[])
    if sheet:(folder/"singing.txt").write_text(sheet,encoding="utf8")
    transcript="".join(row["text"] for row in rows)
    errors=audit(sheet,transcript,converter)
    check=dict(passed=not errors,issues=errors,attempts=[dict(transcript=transcript,segments=rows,issues=errors)])
    return dict(generation=actual,lyrics=actual["lyrics"],seed=seed,readings=readings,lyrics_ref="lyrics.txt",singing_check=check,
                vocal_layout=parent.get("vocal_layout") if issues else plan.get("layout"),
                retake_review=dict(state="listen" if issues else "pending",issues=issues,audition="retake-audition.wav" if issues else None),
                processing=[dict(operation="block_vocal_retake",parent_sha256=plan["parent_sha256"],params=params)]),lyric_cues(lines,sheet,rows,converter)
