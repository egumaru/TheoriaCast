async function stageWav(file, ask) {
  if (file.size <= 0 || file.size > 128 * 1024 * 1024) throw new Error("WAV は128 MiB以内です。");
  const bytes = new Uint8Array(await file.arrayBuffer());
  const digest = new Uint8Array(await crypto.subtle.digest("SHA-256", bytes));
  const sha256 = Array.from(digest, byte => byte.toString(16).padStart(2, "0")).join("");
  const chunks = [];
  const size = 384 * 1024;
  for (let offset = 0; offset < bytes.length; offset += size) {
    const piece = bytes.subarray(offset, offset + size);
    let binary = "";
    for (let start = 0; start < piece.length; start += 8192)
      binary += String.fromCharCode(...piece.subarray(start, start + 8192));
    const result = await ask("/karaoke/chunks", { body: { bytes: btoa(binary) } });
    chunks.push(result.sha256);
  }
  return { sha256, chunks };
}

export function bindKaraoke(form, { ask, action, setMessage, refresh }) {
  const fields = form.elements;
  const design = form.querySelector("#score-design");
  function modeChanged() {
    const mode=fields.mode.value, still=mode==="score-image";
    fields.audio.required=!still; fields.audio.disabled=still;
    fields.cues.required=!still; fields.guide.required=mode!=="lyrics";
    design.hidden=design.disabled=mode!=="score" && !still;
    form.querySelector("#score-page").hidden=!still;
    fields.scorePage.disabled=fields.scoreBpm.disabled=!still;
    form.querySelector("button[type=submit]").textContent=still?"静止画を生成":"動画を生成";
  }
  fields.mode.addEventListener("change",modeChanged);
  modeChanged();
  form.querySelector("#reset-score-design").onclick=()=>{
    for(const input of design.querySelectorAll("[data-score-color]"))input.value="";
    fields.notehead.value=fields.border.value="";
  };
  form.addEventListener("submit", event => {
    event.preventDefault();
    action(async () => {
      const mode = fields.mode.value;
      const noteFile = fields.guide.files[0];
      const cueFile = fields.cues.files[0];
      const guideValue = noteFile ? JSON.parse(await noteFile.text()) : [];
      const guide = guideValue.recipe ?? guideValue;
      const notes = Array.isArray(guide) ? guide : guide.notes;
      if (mode !== "lyrics" && !Array.isArray(notes)) throw new Error("ガイド譜 JSON の notes を確認してください。");
      const raw = cueFile ? await cueFile.text() : "[]";
      const isSrt = cueFile && /\.srt$/i.test(cueFile.name);
      const cueValue = isSrt ? null : JSON.parse(raw);
      const lyrics = Array.isArray(cueValue) ? cueValue : cueValue?.cues ?? cueValue?.provenance?.cues;
      if (!isSrt && !Array.isArray(lyrics)) throw new Error("歌詞 JSON の cues を確認してください。");
      const more = fields.style.value.trim() ? JSON.parse(fields.style.value) : {};
      if (!more || typeof more !== "object" || Array.isArray(more)) throw new Error("詳細設定は JSON オブジェクトです。");
      const style = { width: fields.width.valueAsNumber, height: fields.height.valueAsNumber,
        fps: fields.fps.valueAsNumber, scroll: fields.scroll.valueAsNumber,
        ...(fields.lyrics.value ? { lyrics: fields.lyrics.value } : {}), ...more };
      if (!design.disabled) {
        style.scoreDesign={template:fields.scoreTemplate.value};
        for (const input of design.querySelectorAll("[data-score-color]"))
          if(input.value)style.scoreDesign[input.dataset.scoreColor]=input.value;
        for(const key of ["notehead","border"])if(fields[key].value)style.scoreDesign[key]=fields[key].value;
      }
      const still=mode==="score-image";
      if(still)style.page=fields.scorePage.valueAsNumber;
      else setMessage("音源を転送中です。");
      const audio = still ? undefined : await stageWav(fields.audio.files[0], ask);
      await ask("/karaoke/jobs", { body: { mode, style, input: { title: fields.title.value, audio, ...(isSrt ? { srt: raw } : { lyrics }), notes,
        trackId: guide.source_track ?? cueValue?.id ?? null, bpm: (still && fields.scoreBpm.value ? fields.scoreBpm.valueAsNumber : guide.bpm) ?? null,
        beatsPerBar:guide.beatsPerBar ?? guide.beats_per_bar ?? 4 } } });
      setMessage(still?"五線譜PNGの生成を登録しました。":"カラオケ動画の生成を登録しました。");
      await refresh();
    });
  });
}

export function showKaraokeJobs(list, jobs, { ask, refresh, action, button, empty, element, prefix, server }) {
  list.replaceChildren();
  if (!jobs.length) { list.append(empty("生成したカラオケ動画がここに表示されます。")); return; }
  const modes = { bars: "カラオケ風バー", score: "流れる楽譜", "score-image":"五線譜の静止画", lyrics: "歌詞オーバーレイ" };
  const states = { queued: "待機中", running: "生成中", done: "完了", failed: "失敗" };
  for (const job of jobs) {
    const row = element("article", undefined, "set-row");
    const title = element("div");
    title.append(element("h3", job.title), element("small", (modes[job.mode] ?? "カラオケ動画") + " ・ " + states[job.state]));
    if (job.error) title.append(element("p", job.error, "error-text"));
    const links = element("div", undefined, "buttons");
    const route = "/karaoke/jobs/" + job.id;
    const downloads = [["レシピJSON", "/recipe", "karaoke-recipe.json"]];
    if (job.state === "done") downloads.push([job.mode==="score-image"?"PNGを保存":"動画を保存", "/video", job.id + (job.mode==="score-image"?".png":job.mode === "lyrics" ? ".mov" : ".mp4")]);
    for (const [label, tail, download] of downloads) {
      const link = element("a", label, "button quiet");
      link.href = prefix + route + tail + "?server=" + encodeURIComponent(server);
      link.download = download;
      links.append(link);
    }
    if (job.state === "done") links.append(button("再生成", () => action(async () => {
      await ask(route + "/replay", { body: {} });
      await refresh();
    })));
    row.append(title, links);
    list.append(row);
  }
}
