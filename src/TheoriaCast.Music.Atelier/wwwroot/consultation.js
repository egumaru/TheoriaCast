"use strict";
(() => {
  const form = document.querySelector("#composeForm");
  const help = document.querySelector("#studioHelp");
  const question = document.querySelector("#questionForm");
  const status = document.querySelector("#studioStatus");
  const preview = document.querySelector("#studioPreview");
  const fields = {kind:window.musicText("曲の種類"), theme:window.musicText("テーマ"), lyrics:window.musicText("歌いたい言葉"), style:window.musicText("雰囲気"),
    instruments:window.musicText("楽器・演奏の希望"), seconds:window.musicText("長さ（秒）"), bpm:window.musicText("曲の速さ"), shorts:window.musicText("3分以内に収める"), alternate:window.musicText("もう一台で作る"),prompt_md:window.musicText("曲の指示書")};
  Object.assign(fields,{score_abc:window.musicText("楽譜（ABC 形式）"),readings:window.musicText("読み置換")});
  const storageKey = "theoria.atelier." + (window.atelierServerId || location.origin);
  let current = null;
  let requestId = null;
  let waiting = false;
  let remeasure = null;
  let measureTimer;

  function draft() {
    return Object.fromEntries(Object.keys(fields).map(key => {
      if(key==="readings")return [key,window.compositionSpec?.().readings??{}];
      const input = form.elements.namedItem(key);
      if (input.type === "checkbox") return [key, input.checked];
      if (input.type === "number") return [key, input.value === "" ? null : Number(input.value)];
      return [key, input.value];
    }));
  }
  function setField(key, value) {
    if(key==="readings"){
      form.elements.reading_rules.value=Object.entries(value??{}).map(([word,kana])=>word+" → "+kana).join("\n");return;
    }
    const input = form.elements.namedItem(key);
    if (input.type === "checkbox") input.checked = value;
    else {
      if (key === "style" && value && !Array.from(input.options).some(o => o.value === value))
        input.add(new Option(value, value));
      input.value = value ?? "";
    }
  }
  function remember() {
    sessionStorage.setItem(storageKey, JSON.stringify({id:requestId, draft:draft(), question:question.elements.question.value}));
  }
  function describe(key, value) {
    if(key==="readings")return Object.entries(value??{}).map(([word,kana])=>word+" → "+kana).join("\n");
    if (key === "kind") return value === "generate_vocal" ? window.musicText("歌のある曲") : window.musicText("楽器だけ");
    if (typeof value === "boolean") return value ? window.musicText("使う") : window.musicText("使わない");
    if (key === "style") return [...form.elements.style.options].find(o => o.value === value)?.text || value;
    return value == null || value === "" ? window.musicText("未入力") : String(value);
  }
  function control(label, fn, available = () => true) {
    const button = el("button", label);
    button.type = "button";
    button.disabled = !available();
    button.onclick = async () => {
      button.disabled = true;
      try { await fn(); } catch (e) { status.textContent = e.message; } finally { button.disabled = !available(); }
    };
    preview.append(button);
    return button;
  }
  function same(key,a,b) {
    if(key==="readings"){
      const left=a??{},right=b??{},keys=Object.keys(left);
      return keys.length===Object.keys(right).length && keys.every(k=>Object.hasOwn(right,k) && left[k]===right[k]);
    }
    if(typeof a==="string" && typeof b==="string")return a.replace(/\r\n?/g,"\n")===b.replace(/\r\n?/g,"\n");
    return a===b;
  }
  async function decide(id,decision,applied_fields) {
    const path = "/studio/requests/" + id;
    try {
      return await api(path + "/decision", "POST", {decision,applied_fields});
    } catch (error) {
      const latest = await api(path).catch(() => null);
      if (!latest || requestId !== id || latest.status === current?.status) throw error;
      show(latest);
      // A retry after a lost response may confirm the exact decision already submitted.
      const recorded = latest.applied_fields ?? [];
      const requested = applied_fields ?? [];
      if (latest.status === decision && recorded.length === requested.length &&
          requested.every(key => recorded.includes(key))) return latest;
      return null;
    }
  }
  function show(record) {
    clearTimeout(measureTimer);
    remeasure=null;
    current = record;
    preview.replaceChildren();
    if (record.status === "waiting") {
      status.textContent = window.musicText("Codex に渡す依頼文を、いつもの Codex の会話に貼り付けてください。返事はここに届きます。");
      const task = window.musicText("TheoriaCast.Music の作曲相談 ") + record.id + window.musicText(" を get_studio_request で読み、私への提案を suggest_in_studio で画面に返してください。");
      const label = el("label", window.musicText("Codex に渡す依頼文"));
      const copy = el("textarea");
      copy.readOnly = true;
      copy.value = record.diagnosis?task+"\nretune_vocal_recipe (consultation_id="+record.id+")":task;
      label.append(copy);
      preview.append(label);
      control(window.musicText("依頼文をコピー"), async () => {
        copy.select();
        if (navigator.clipboard?.writeText) await navigator.clipboard.writeText(copy.value);
        else if (!document.execCommand("copy")) { status.textContent = window.musicText("選択した依頼文をコピーしてください。"); return; }
        status.textContent = window.musicText("依頼文をコピーしました。Codex の会話に貼り付けてください。");
      });
    } else if (record.status === "suggested") {
      status.textContent = window.musicText("Codex から提案が届きました。");
      preview.append(el("p", record.reply));
      const changes = Object.entries(record.changes || {}).filter(([key, value]) =>
        Object.hasOwn(fields,key) && value!=null && !same(key,record.draft[key],value));
      const selectionKey = storageKey + ".selection." + record.id;
      let savedFields;
      if (record.diagnosis) {
        try { savedFields = JSON.parse(sessionStorage.getItem(selectionKey)); } catch { /* Use all proposed changes. */ }
      }
      const selected = new Map(changes.filter(([key]) => !Array.isArray(savedFields) || savedFields.includes(key)));
      const choices=[];
      for (const [key, value] of changes) {
        const row = el("details");
        row.open = true;
        row.append(el("summary", fields[key]));
        if (record.diagnosis) {
          const label=el("label"), pick=el("input");
          pick.type="checkbox";pick.checked=selected.has(key);pick.value=key;
          label.append(pick,window.musicText("採用する項目")+" · "+fields[key]);row.append(label);
          choices.push(pick);
        }
        row.append(el("p", window.musicText("相談時　")),el("pre",describe(key,record.draft[key])),
          el("p", window.musicText("提案　")),el("pre",describe(key,value)));
        preview.append(row);
      }
      let measure=()=>{};
      if(record.diagnosis && changes.length){
        const measured=el("details"),content=el("div");
        measured.append(el("summary",window.musicText("提案後の音数・モーラ密度")),content);
        preview.append(measured);
        let revision=0;
        measure=()=>{
          const version=++revision;
          content.replaceChildren();
          let revised;
          try { revised={...draft(),...Object.fromEntries(selected)}; }
          catch(e){ content.textContent=e.message;return; }
          api("/composition/diagnose","POST",{track_id:record.diagnosis.meta?.track_id,draft:revised,extended:true}).then(report=>{
            if(version===revision && measured.isConnected)window.renderVocalDiagnosis?.(content,report);
          }).catch(e=>{if(version===revision)content.textContent=e.message;});
        };
        remeasure=measure;
        measure();
      }
      const apply=control(changes.length ? window.musicText("この提案を下書きに使う") : window.musicText("確認した"), async () => {
        const values = draft();
        const accepted=[...selected];
        if (record.diagnosis && changes.length > 0 && accepted.length === 0) return;
        const conflicts = accepted.filter(([k,v]) => !same(k,values[k],record.draft[k]) && !same(k,values[k],v));
        if (conflicts.length) {
          status.textContent = conflicts.map(([k]) => fields[k]).join(window.musicText("、")) + window.musicText("は相談の後で編集されました。今の下書きで改めて相談できます。");
          return;
        }
        preview.inert = form.inert = question.inert = true;
        try {
          const result = await decide(record.id,"applied",accepted.length ? accepted.map(([k])=>k) : undefined);
          if (!result) return;
          for (const [k,v] of accepted) setField(k,v);
          kindChanged();
          form.dispatchEvent(new Event("input",{bubbles:true}));
          remember();
          show(result);
        } finally { preview.inert = form.inert = question.inert = false; }
      }, () => !record.diagnosis || changes.length === 0 || selected.size > 0);
      for(const pick of choices)pick.onchange=()=>{
        if(pick.checked)selected.set(pick.value,record.changes[pick.value]);else selected.delete(pick.value);
        sessionStorage.setItem(selectionKey, JSON.stringify([...selected.keys()]));
        apply.disabled=selected.size===0;
        measure();
      };
    } else {
      sessionStorage.removeItem(storageKey + ".selection." + record.id);
      status.textContent = record.status === "applied" ? window.musicText("提案を確認しました。下書きはこのまま編集・予約できます。") : window.musicText("相談を閉じました。");
      if (record.status === "applied") preview.append(el("p", Array.isArray(record.applied_fields)
        ? window.musicText("採用した項目") + " · " + record.applied_fields.map(k => fields[k] ?? k).join(window.musicText("、"))
        : window.musicText("採用項目の個別記録はありません。")));
      return;
    }
    control(window.musicText("相談を閉じる"), async () => {
      const result = await decide(record.id,"closed");
      if (result) show(result);
    });
  }
  async function poll() {
    if (!requestId || waiting || (current && current.status !== "waiting")) return;
    const id = requestId;
    try {
      const record = await api("/studio/requests/" + id);
      if (requestId === id && current?.status !== record.status) show(record);
    } catch (e) { if (requestId === id) status.textContent = e.message; }
  }
  async function ask(diagnose=false,track=null) {
    if (waiting) return;
    question.inert = waiting = true;
    try {
      const result = await api("/studio/requests", "POST", {question:question.elements.question.value, draft:draft(), replaces:requestId,diagnose_vocals:diagnose,track_id:track});
      if (requestId) sessionStorage.removeItem(storageKey + ".selection." + requestId);
      requestId = result.id;
      remember();
      show(result);
    } catch (e) { status.textContent = e.message; } finally { question.inert = waiting = false; }
  }
  question.onsubmit=e=>{e.preventDefault();return ask();};
  window.askVocalRetune=track=>{
    help.open=true;
    question.elements.question.value=window.musicText("診断の音数予算と歌唱監査を参照し、歌詞と読みの変更案を返してください。");
    return ask(true,track);
  };
  try {
    const saved = JSON.parse(sessionStorage.getItem(storageKey));
    if (saved) {
      for (const [k,v] of Object.entries(saved.draft)) if (k in fields) setField(k,v);
      question.elements.question.value = saved.question || "";
      requestId = saved.id;
      help.open = Boolean(requestId);
      kindChanged();
    }
  } catch { sessionStorage.removeItem(storageKey); }
  form.addEventListener("input", event=>{
    try{remember();}catch{/* Allow incomplete reading input while typing. */}
    if (!["lyrics","reading_rules","score_abc","kind"].includes(event.target.name)) return;
    clearTimeout(measureTimer);
    if(remeasure)measureTimer=setTimeout(()=>remeasure?.(),200);
  });
  question.addEventListener("input", remember);
  poll();
  window.setInterval(poll, 1500);
})();
