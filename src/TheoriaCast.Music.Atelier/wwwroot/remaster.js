"use strict";
(() => {
  const source = document.querySelector("#editForm select[name=source]");
  if (!source) return;
  const t = (ja,en) => document.documentElement.lang === "en" ? en : ja;
  const panel = el("details");
  source.closest("label").after(panel);
  panel.append(el("summary",t("配信用リマスタ（自動チューン）","Distribution remaster")));
  panel.append(el("p",t("選んだ曲から試聴用のWAVを作ります。原盤はそのまま残ります。","Render an audition WAV from the selected track. Your original is preserved.")));
  const label=el("label",t("仕上がり","Preset")),preset=el("select");
  for (const [value,ja,en] of [["gentle","控えめ · −16 LUFS","Gentle · −16 LUFS"],["standard","標準 · −14 LUFS","Standard · −14 LUFS"],["strong","しっかり · −13 LUFS","Strong · −13 LUFS"]])
    preset.add(new Option(t(ja,en),value));
  preset.value="standard";label.append(preset);panel.append(label);
  const manual=el("details"),params=el("div"), inputs={};
  manual.append(el("summary",t("手動調整","Manual adjustments")),params);panel.append(manual);
  for(const [key,title] of [["target_lufs",t("目標音量 (LUFS)","Target loudness (LUFS)")],["ceiling_dbtp",t("ピーク上限 (dBTP)","Peak ceiling (dBTP)")],
    ["ratio",t("コンプレッサー比率","Compression ratio")],["max_gr_db",t("最大圧縮量 (dB)","Max reduction (dB)")],["threshold_dbfs",t("圧縮しきい値 (dBFS)","Compressor threshold (dBFS)")],
    ["attack_ms","Attack (ms)"],["release_ms","Release (ms)"],["saturation",t("サチュレーション (0–1)","Saturation (0–1)")],
    ["lookahead_ms",t("先読み (ms)","Lookahead (ms)")],["limiter_release_ms","Limiter release (ms)"]]){
    const field=el("label",title),input=el("input");
    input.type="number";input.step="any";input.placeholder=t("プリセット値","Preset default");
    field.append(input);params.append(field);inputs[key]=input;
  }
  const eq=el("fieldset"),bands=[];
  eq.append(el("legend",t("帯域別EQ","EQ bands")));manual.append(eq);
  for (const range of ["60–120 Hz","250–500 Hz","4–8 kHz","8–12 kHz"]){
    const row=el("div"),band={};row.className="pair";row.append(el("strong",range));
    for(const key of ["hz","q","db"]){
      const cell=el("label",{hz:t("中心 (Hz)","Center (Hz)"),q:"Q",db:t("増減 (dB)","Gain (dB)")}[key]),input=el("input");
      input.type="number";input.step="any";cell.append(input);row.append(cell);band[key]=input;
    }
    bands.push(band);eq.append(row);
  }
  let presets, presetServer;
  const unsupported=t("この接続先のリマスタ機能を確認できません。APIと接続用MCPを更新してから開き直してください。","Remaster unavailable. Update the selected API and MCP connector, then reopen this panel.");
  function defaults(){
    const values=presets?.find(p=>p.preset===preset.value);
    if(!values)return;
    for(const [key,input] of Object.entries(inputs))input.placeholder=values[key]??t("自動","Auto");
    bands.forEach((band,index)=>Object.entries(band).forEach(([key,input])=>{input.placeholder=values.eq[index][key];}));
  }
  let loading=0, pending;
  async function loadPresets(){
    if(!panel.open)return;
    const server=window.atelierServerId;
    if((presets && presetServer===server) || pending?.server===server && pending)return;
    const attempt=++loading;
    pending={server};
    presets=presetServer=undefined;
    start.disabled=true;
    status.textContent=t("接続先のプリセットを確認中…","Checking the selected server…");
    try{
      const available=await api("/creator/remaster/presets");
      if(attempt!==loading)return;
      if(server!==window.atelierServerId)return;
      if(!Array.isArray(available) ||
         ![...preset.options].every(option=>available.some(p=>p.preset===option.value && p.eq?.length===4)))
        throw Error(unsupported);
      presets=available;presetServer=server;defaults();start.disabled=false;status.textContent="";
    }catch(e){
      if(attempt===loading)status.textContent=e.message===unsupported?unsupported:
        t("プリセット取得失敗。接続とAPIの対応を確認し、開き直してください。","Could not load presets. Check the connection and API support, then reopen this panel.");
    }finally{
      if(attempt===loading){
        pending=undefined;
        if(window.atelierServerId!==server)void loadPresets();
      }
    }
  }
  panel.addEventListener("toggle",loadPresets);
  preset.addEventListener("change",defaults);
  const start=el("button",t("リマスタを作成","Render remaster")),status=el("p"),result=el("div");
  start.type="button";start.disabled=true;status.setAttribute("role","status");panel.append(start,status,result);
  let serial=0;
  function clear(){
    serial++;result.querySelector("audio")?.pause();result.replaceChildren();
    start.disabled=!presets || presetServer!==window.atelierServerId;
    if(!start.disabled)status.textContent="";
    else if(presets && presetServer!==window.atelierServerId)void loadPresets();
  }
  source.addEventListener("change",clear);
  panel.addEventListener("input",clear);
  document.querySelector("nav")?.addEventListener("click",()=>result.querySelector("audio")?.pause());
  start.onclick=async()=>{
    clear();
    const token=serial, track=source.value, server=window.atelierServerId;
    const current=()=>serial===token && source.value===track && window.atelierServerId===server;
    try {
      if(!track)throw Error(t("曲を選択してください。","Select a track."));
      if(!presets || presetServer!==server)throw Error(unsupported);
      const settings={preset:preset.value};
      for(const [key,input] of Object.entries(inputs))if(input.value!=="")settings[key]=input.valueAsNumber;
      if(bands.some(b=>Object.values(b).some(i=>i.value!==""))){
        if(!presets)throw Error(t("プリセットの読み込みを待ってください。","Wait for the preset settings to load."));
        const fallback=presets.find(p=>p.preset===preset.value);
        settings.eq=bands.map((b,i)=>Object.fromEntries(Object.entries(b).map(([k,input])=>[k,input.value===""?fallback.eq[i][k]:input.valueAsNumber])));
      }
      start.disabled=true;status.textContent=t("音源を測定して書き出しています…","Measuring and rendering…");
      let job=await api("/creator/remaster","POST",{track,kind:"remaster",remaster:settings});
      while(current() && ["queued","running"].includes(job.state)){
        status.textContent=job.state==="queued"?t("順番待ち","Queued"):t("測定・処理中","Measuring and rendering");
        await new Promise(resolve=>setTimeout(resolve,1500));if(!current())return;
        job=await api("/creator/jobs/"+encodeURIComponent(job.id));
      }
      if(!current())return;
      if(job.state!=="done" || job.recipe?.verification?.status!=="verified")throw Error(job.error||t("検証に失敗しました。","Verification failed."));
      const meters=job.recipe.measurements, table=el("table");
      for(const [title,cells] of [["",["LUFS","dBTP","LRA (LU)"]],[t("原盤","Source"),[meters.before.lufs,meters.before.dbtp,meters.before.lra]],
        [t("リマスタ","Remaster"),[meters.after.lufs,meters.after.dbtp,meters.after.lra]]]){
        const row=el("tr");row.append(el("th",title));for(const value of cells)row.append(el(title?"td":"th",value));table.append(row);
      }
      const audio=el("audio");audio.controls=true;audio.preload="none";
      const base="/creator/jobs/"+encodeURIComponent(job.id);
      audio.src=base+"/remaster.wav";
      const link=el("a",t("WAVと検証レシピを保存（ZIP）","Download WAV and verified recipe (ZIP)"));link.href=base+"/download";link.download="remaster-"+job.id+".zip";
      result.append(table,audio,link);status.textContent=t("検証済み · 試聴できます。","Verified · Ready to audition.");
    }catch(e){if(current())status.textContent=e.message;}
    finally{if(serial===token)start.disabled=false;}
  };
})();
