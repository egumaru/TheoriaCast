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
  function control(label, fn) {
    const button = el("button", label);
    button.type = "button";
    button.onclick = async () => {
      button.disabled = true;
      try { await fn(); } catch (e) { status.textContent = e.message; } finally { button.disabled = false; }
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
  function decide(id,decision,applied_fields) {
    return api("/studio/requests/" + id + "/decision", "POST", {decision,applied_fields});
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
      const selected=new Map(changes);
      const choices=[];
      for (const [key, value] of changes) {
        const row = el("details");
        row.open = true;
        row.append(el("summary", fields[key]));
        if (record.diagnosis) {
          const label=el("label"), pick=el("input");
          pick.type="checkbox";pick.checked=true;pick.value=key;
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
        const conflicts = accepted.filter(([k,v]) => !same(k,values[k],record.draft[k]) && !same(k,values[k],v));
        if (conflicts.length) {
          status.textContent = conflicts.map(([k]) => fields[k]).join(window.musicText("、")) + window.musicText("は相談の後で編集されました。今の下書きで改めて相談できます。");
          return;
        }
        form.inert = question.inert = true;
        try {
          const result = await decide(record.id,"applied",accepted.length ? accepted.map(([k])=>k) : undefined);
          for (const [k,v] of accepted) setField(k,v);
          kindChanged();
          form.dispatchEvent(new Event("input",{bubbles:true}));
          remember();
          show(result);
        } finally { form.inert = question.inert = false; }
      });
      for(const pick of choices)pick.onchange=()=>{
        if(pick.checked)selected.set(pick.value,record.changes[pick.value]);else selected.delete(pick.value);
        apply.disabled=selected.size===0;
        measure();
      };
    } else {
      status.textContent = record.status === "applied" ? window.musicText("提案を確認しました。下書きはこのまま編集・予約できます。") : window.musicText("相談を閉じました。");
      return;
    }
    control(window.musicText("相談を閉じる"), async () => show(await decide(record.id,"closed")));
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
  form.addEventListener("input", ()=>{
    try{remember();}catch{/* Allow incomplete reading input while typing. */}
    clearTimeout(measureTimer);
    if(remeasure)measureTimer=setTimeout(()=>remeasure?.(),200);
  });
  question.addEventListener("input", remember);
  poll();
  window.setInterval(poll, 1500);
})();
