---
name: theoriacast-music
description: "歌詞を直す前に、元のテイクと変更したい行をAIに伝えます。音のアトリエのMCPに接続したAIが相談を読み、歌詞や曲の指示書の変更案を画面に返します。内容を確かめてから適用し、作曲を予約できます。 Compose music and revise generated tracks through the TheoriaCast.Music MCP server. Use when working with Sound Atelier, an open composition consultation, BGM or vocal jobs, pronunciation corrections, waveform edits, mixes, take reproduction, or track review."
---


配信用リマスタの前に接続中のAPIのプリセットとMCPの操作一覧を確認してください。公開版0.2.5のMCPには remaster_track がありません。対応版では remaster_track に track と settings を渡し、get_export で検証結果を確認します。自動採用や転送は行いません。

# Compose and revise music

## 時間軸オートメーション / Automation

1. Check the selected shelf with `get_music_versions` and verify that the `mix_projects` tool advertises automation. Use its `input` argument for each command. Stop on older servers. Read the current project with `{"action":"get","project":"PROJECT"}` and keep the returned head. Preserve clips, DSP ordering and source hashes. Save a named snapshot first.
2. Set manifest.schema to `theoriacast.automation-mix/v4`. Merge the following entry into the chosen track's `automation` array. Preserve unrelated curves. At 48,000 frames/second these absolute project coordinates lower the lane by 12 dB from 2 to 4 seconds, with one-second ramps. Values replace the static parameter, so use the original level for the first and last points.

```json
{"processor":"mixer","parameter":"gain_db","interpolation":"linear","points":[{"sample":48000,"value":0},{"sample":96000,"value":-12},{"sample":192000,"value":-12},{"sample":240000,"value":0}]}
```

3. Use strictly increasing nonnegative integer samples, 1–4096 points and one curve per target. Linear interpolates values in their native units, step holds until the next point. The first and last values extend to the edges. Use mixer or an existing gain_pan ID for gain_db or pan, a compressor ID for threshold_db, or a limiter ID for ceiling_db. For a fade, ramp from −120 dB to the intended gain. Ducking uses explicit intervals.
4. `save` with project, expected (latest head) and the entire manifest. Check revision.changes.updated_tracks and the pinned curves. After each mutation use the new head. On conflict read again. `render` with project and expected, keep the render revision ID and poll `get_export` using the job ID. Record recipe.verification.wav_sha256.
5. 復元は `history` で対象版を確かめ、`{"action":"rollback","project":"PROJECT","expected":"HEAD","revision":"RENDER"}`。元の歌声や伴奏が残っていることを確認し、`{"action":"regenerate","project":"PROJECT","revision":"RENDER"}` を実行する。返されたジョブを追跡してWAVのハッシュを照合する。自動採用や公開はしない。

Use the MCP server connected to the user's Atelier. Codex and Claude Code share the tools and can answer the same GUI consultation. Calls use the server selected in that Atelier. In the tool picker names may have the configured MCP server name as a prefix. Read the Japanese guide when working in Japanese. [日本語](references/ja.md)

## Start from a draft

When the user is working in the GUI, open the ID they shared with `get_studio_request({"id":"…"})`. If they asked about an open request without an ID, use `list_studio_requests` and match the question. Use the question, language, theme and draft as the brief. Return advice with `suggest_in_studio`. Keep suggested changes to fields the request concerns. The person can preview and apply the result in their browser.

```json
{"id":"REQUEST_ID","reply":"A sparse piano opening leaves room for the spoken introduction.","changes":{"prompt_md":"Open with solo piano. Add soft strings after the opening phrase. End with a short, clean cadence."}}
```

For a request to generate music directly, call `get_nodes`, then `submit_job`. Job types available depend on configured engines. Supply a theme, mood and target seconds. Put performance directions in `prompt_md`; the lyrics field contains only the lines to sing. For the Japanese vocal adapter use kana reading substitutions across the whole lyric sheet. Optional `seed`, `bpm` and vocal `score_abc` can be included in the spec.

```json
{"spec":{"type":"generate_bgm","theme":"Opening a family photo album","style":"gentle piano and acoustic guitar","seconds":30,"priority":"interactive"}}
```

For a lyric rewrite, read the consultation's current `draft.lyrics`. Return the complete revised lyrics in `changes.lyrics`, preserving the other lines, line breaks and language. For example, changing only the second line of “To the morning market / Let us walk along with the wind” gives:

```json
{"id":"REQUEST_ID","reply":"The shorter second line fits in one breath.","changes":{"lyrics":"To the morning market\nWalk with the wind"}}
```

For a local lyric change in a finished take, diagnose the score with editable blocks and use the selected-block retake workflow below. For a whole-song rewrite, use the original composition settings and the revised lyric sheet. A pronunciation fix keeps the written lyrics and applies the supplied readings to matching text across the sheet. For subtitle-only edits, read the existing cues and send the complete desired cue list, including unchanged lines. The optional timing map moves the mixed voice and backing together.

## Follow and revise a take

Use `get_job({"id":"JOB_ID"})` for state and position. Queued jobs wait until a matching device has spare resources. Reuse the returned ID on subsequent checks. For a completed job follow its `track` with `get_track({"id":"TRACK_ID"})`. Read the measured duration, provenance, cues and the vocal audit with its attempts and unresolved issues. Report an interrupted or failed job with its recorded reason. Playback URLs are relative to the selected Atelier. Use `list_jobs` or `list_tracks` to find existing work.

| Goal | Tool | Example arguments |
|---|---|---|
| Correct a Japanese reading | `fix_readings` | `{"track":"VOCAL_ID","readings":{"市場":"しじょう"}}` |
| Trim and fade | `edit_track` | `{"track":"ID","start":2,"end":12,"fade_in":0.2,"fade_out":1}` |
| Replace a passage | `edit_track` | `{"track":"ID","start":4,"end":8,"replacement":"DONOR","replacement_start":1}` |
| Move a vocal and its accompaniment | `edit_track` | `{"track":"ID","timing":[{"from":4,"to":4.5}]}` |
| Change captions | `edit_track` | `{"track":"ID","cues":[{"start":0,"end":3.5,"text":"Morning comes"}]}` |
| Join with a crossfade | `mix_tracks` | `{"clips":[{"track":"A","gain":1},{"track":"B","gain":0.8}],"mode":"join","crossfade":1}` |
| Check selection | `get_review` | `{"track":"ID"}` |
| Mark as a favorite | `set_review` | `{"track":"ID","review":{"favorite":true}}` |

Check source and donor durations first. Times are seconds. Map bar selections using the known tempo, beats per bar and first downbeat. Each render creates a new track. Return the new job ID and verify the resulting track. Set adoption only when requested; MCP decisions record Codex as reviewer.

## Hand over finished files

After `get_job` reports `done`, follow its `track` with `get_track`. Return the track ID and resolve its `audio` path against the listener's local Atelier (default `http://localhost:39395`). In Library, expand **Lyrics and settings** and choose **Save audio** for a WAV on the user's computer. For text or a recipe, offer the files actually listed in `provenance.materials`. **Save composition bundle** downloads the composition settings and available materials. Download the WAV separately when handing over a recording and its project. A completed edit or mix has its own track ID. [Illustrated download instructions](https://theoriacast.online/guide/en/#downloads)

For exact reproduction, call `get_generation({"track":"ID"})` on a take with a frozen recipe. Pass the returned document intact to `replay_generation({"document":…})`. Verify `result.replay_verified` and `result.sha256` after completion. Changing an instruction, seed or score creates a variation. An older track, edit or mix may have no frozen generator recipe. Never describe a queued replay as a verified match.

## 静止ミックスの制作と巻き戻し

Music API 0.2.5 以降で音量・音色・残響を調整する場合は、[トラックのDSPと音量測定](references/mix-dsp.md) に従って `get_export` のピーク・LUFS・クリッピング数を比較する。

Music API 0.2.4 以降で区間を並べたり反復する場合は、[クリップ編集とループ検証](references/timeline-clips.md) を使う。MCP の `mix_projects` で配置・移動・トリム・フェード・反復・削除を行う。

中央の曲棚（Music API 0.2.3以降）のMCPで `mix_projects` を使う。すべての引数を `input` に入れる。

1. `get_track` で素材のテイクIDを確認する。`{"input":{"action":"create","manifest":{"title":"試聴ミックス","tracks":[]}}}` を送り、返った `project` と `head` を控える。
2. トラック追加は `action:"save"`。以後の編集に `project` と `expected:直前のhead` を渡す。`manifest` は全体を送り、`tracks` に例として `[{"id":"backing","take":"伴奏ID"},{"id":"chorus","take":"コーラスID"},{"id":"guide","take":"ピアノID"}]` を入れる。返却マニフェストには各WAVのSHA-256が入る。
3. バランス調整も `save`。直前の `revision.manifest` をコピーし、レーンの `gain_db`、`pan`（左−1、中央0、右1）、`mute`、`solo`、`invert_polarity` と全体の `master_gain_db` を変更する。位置 `start_sample` は48 kHzの整数フレーム（0.4秒なら19200）。`bpm` はメモ。モノラルは左右に送り、パンは反対側を減衰させる。ソロ中もミュートを優先する。
4. `snapshot` に `label`・`expected` を渡し、戻りたい版の `head` を控える。`render` に現在の `expected` を渡し、返った `job` を `get_export({"id":"ジョブID"})` で完了まで確認する。`recipe.result_track` を `get_track` で開くと試聴待ちのWAV、`audio_package` にはWAVとレシピが入る。ピーク超過は `recipe.analysis.clipped_samples` に出るので、必要に応じてマスターを下げて別の版を作る。
5. `history` で構成・差分・保持状態を確認し、`rollback` に戻したい `revision` と現在の `expected` を渡す。復元された `head` で再度 `render` する。以前のレンダーと `recipe.verification.wav_sha256` を比較できる。競合時は `get` で最新構成を取り直す。
6. 古いレンダーだけを再生成する場合は `regenerate` に `project` と**書き出した版**の `revision` を渡して同じようにジョブを確認する。プロジェクト一覧は `list`。通常は採用版と最新3レンダーのWAVを保持し、ほかの版は試聴・ダウンロード時にもレシピから再生成する。原テイクが必要。

## 譜面診断と部分再歌唱

1. テイクを調べるには `diagnose_vocal_take` に `input.track_id`、生成前は `input.draft` を渡す。区間の音数、モーラ密度、未解決の読みを確認する。密度は未較正。声部混入・説明調・Whisperの実測、波形用のブロックとマーカーが必要なら、例は `diagnose_vocal_take({"input":{"track_id":"TAKE_ID","extended":true}})`。原詞との差は耳確認の候補として伝える。
2. 作曲相談の依頼は `retune_vocal_recipe` に `consultation_id` を渡す。診断済みの小節・フレーズ予算を守り、元歌詞と修正理由を示す。歌唱指示は歌詞に混ぜない。`suggest_in_studio` の `changes` には歌詞、読み辞書、必要な場合の譜面など、採用してほしい項目だけを入れる。利用者が差分を確認して下書きに採用する。
3. 波形のブロック編集では `lyric_blocks` の ID・小節範囲・歌詞を使い、`measure_vocal_blocks` に `track_id`、`input_sha256`、`blocks` を渡す。再生・診断・編集で生成を始めない。利用者が対象を選んで再歌唱を依頼した場合に `retake_vocal_blocks` に同じ入力を渡す。どちらも引数全体は `{"input":{"track_id":"…","input_sha256":"…","blocks":[{"id":"…","start_bar":2,"end_bar":3,"lyrics":"歌う言葉"}]}}`。IDとハッシュは拡張診断結果から取り、小節は1始まりで終了小節を含む。結果は新しいテイク。分離に問題がある場合は `retake_review` と試聴音源を確認する。

**Development branch only (after 0.2.5): selective lyric retuning.** For one user request to retune a lyric, use the consultation ID with `retune_vocal_recipe`, propose the replacements via `suggest_in_studio`, and report the request ID. The author can check individual fields, remeasure the combination and apply it in Atelier. After adoption, read `applied_fields` in the `get_studio_request` response. It lists the changed fields applied to the draft. In ordinary consultations the UI applies all changed fields without checkboxes. A proposal matching the original value is omitted, so absence alone does not indicate rejection. A null list has no per-field record. Generate audio only on a separate explicit request.
