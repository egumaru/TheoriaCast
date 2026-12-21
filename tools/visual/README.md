# Sample-timed vocal guides

This is the offline renderer used when compositing a karaoke video. It uses Pillow and Python 3.10 or newer. It never writes to the source audio, lyric cues or pitch analysis.

```python
from vocal_roll import Note, View, VocalRoll

view = View(width=810, height=52, cursor=207, speed=207, rate=48000)
roll = VocalRoll(view, [Note(73100, 94020, 64), Note(98826, 124895, 65)])
# Use the presentation timestamp relative to the start of this song.
image = roll.render(now=90000)
```

The caller supplies a sample index on the source clock for every frame. For example, a frame at 24 fps advances 2,000 samples at 48 kHz. For variable frame rates, convert the actual timestamp to the sample clock. Do not advance a fixed pixel counter.

Each note occupies a half-open interval. Omit rests, analysis placeholders and chord-only holds. Use one pitch source per lane. Past notes are muted mauve, the current note is warm gold, and upcoming notes are rose. The viewport remains visible during gaps between lines. The introductory and trailing silence in note mode have no previews. Subpixel intervals can occupy a single pixel. Two simultaneous pitches can share a column.

For a measured continuous curve, use `PitchTrace(view, points)` with a sorted sequence of pairs of sample index and vertical pixel coordinate. Mark gaps with `None`. This mode keeps the shape of the source trace and colours a small span under the cursor. Supply only the trace or only the notes.

Run the pixel and timing checks from the repository root.

```text
python -m unittest discover -s tools/visual
```

## 日本語

オフライン合成用の歌唱レーンです。曲頭をゼロとする再生時刻をサンプル数で渡します。可変フレームレートの映像では各フレームの表示時刻を使います。音符の開始時刻を含み、終了時刻を含みません。コードの保持や無音を音高として渡さないでください。

歌唱済みはくすんだ紫、現在は金、これから歌う音はピンクで描きます。行間では前後の音符を残し、最初の歌い出し前と終端では先読みを消します。連続した実測音程を使う場合は `PitchTrace` を選び、音のない点を `None` にします。1つのレーンで音符と音程線を同時に重ねないでください。