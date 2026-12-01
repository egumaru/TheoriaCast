"use strict";
(() => {
  const t=(ja,en)=>document.documentElement.lang==="en"?en:ja;
  const form=$("#composeForm"), host=$("#vocalDiagnosis");
  const run=$("#checkVocalScore"), result=$("#vocalResult");
  let generation=0;
  const number=v=>Number.isFinite(v)?Number(v.toFixed(3)).toString():"—";
  function measurements(report){
    const s=report.summary,badges=el("span");badges.className="vocal-measurements";
    const add=text=>badges.append(el("span",text));
    add(t("譜面 ","Score ")+number(s.score_seconds)+t("秒 ／ 目標 "," s / target ")+number(s.target_seconds)+t("秒"," s"));
    add(t("密度 ","Density ")+number(s.overall_density_ratio)+t("（未較正）"," (uncalibrated)"));
    if(report.vocal_bleeds.length)add(t("歌唱声部の混入 ","Vocal bleed · ")+report.vocal_bleeds.length+t("区間"," sections"));
    const lines=new Set(report.explanatory_flags.map(f=>f.line_index));
    if(lines.size)add(t("歌詞の見直し候補 ","Lyric review · ")+lines.size+t("行"," lines"));
    return badges;
  }
  function button(parent,label,callback){
    const b=el("button",label);b.type="button";parent.append(b);
    b.onclick=async()=>{b.disabled=true;try{await callback();}catch(e){notice(e.message);}finally{b.disabled=false;}};
    return b;
  }
  function display(parent,report){
    parent.replaceChildren();
    if(!report.summary){parent.append(el("p",report.reason));return;}
    const s=report.summary;
    parent.append(el("p",t("全曲の発音数 ","Note attacks ")+s.overall_note_capacity));
    if(!parent.closest(".track-vocal-diagnosis"))parent.append(measurements(report));
    if(report.unresolved_tokens?.length)parent.append(el("p",t("読みを指定すると密度を計算できます　","Add readings to measure density · ")+report.unresolved_tokens.join("、")));
    const table=el("table"), head=el("tr");
    for(const label of [t("区間","Section"),t("小節","Bars"),t("発音数","Attacks"),t("密度","Density"),"Whisper"])head.append(el("th",label));
    table.append(head);
    for(const section of report.sections){
      const row=el("tr");
      for(const text of [section.section,section.start_bar+"–"+section.end_bar,section.total_capacity,number(section.density_ratio),
        section.audit_findings?.listening_candidate?t("耳確認の候補","Listen back"):"—"])row.append(el("td",text));
      table.append(row);
    }
    parent.append(table);
    for(const bleed of report.vocal_bleeds){
      const range=bleed.start_bar+"–"+bleed.end_bar;
      parent.append(el("p",bleed.section+" · "+range+t("小節　歌唱声部 "," bars · vocal ")+bleed.vocal_attacks+
        t("音、演奏声部 "," attacks, instrumental ")+bleed.ins_attacks+t("音"," attacks")));
    }
    for(const section of report.sections.filter(s=>s.audit_findings?.listening_candidate)){
      const panel=el("details"),a=section.audit_findings;
      panel.append(el("summary",section.section+" · "+t("耳確認の候補","Listen back")),el("pre",a.original),el("pre","Whisper · "+a.transcript),
        el("p",t("異なる部分　","Difference · ")+(a.difference?.expected||"∅")+" → "+(a.difference?.heard||"∅")));parent.append(panel);
    }
    const a=report.audit_findings;
    if(a){
      const panel=el("details");panel.append(el("summary",t("原詞とWhisper転写（全曲）","Lyrics and Whisper transcript")),el("pre",a.original),el("pre",a.transcript||"—"));
      for(const issue of a.issues??[])panel.append(el("p",issue));parent.append(panel);
    }else parent.append(el("p",report.meta.track_id?t("保存済みの歌唱監査はありません。","No saved vocal audit."):t("生成前のため、歌唱監査はありません。","Vocal audit is available after generation.")));
    for(const f of report.summary.conflicts)parent.append(el("p",f.source+" · "+f.kind+" · "+f.expected+" / "+f.actual));
    for(const f of report.explanatory_flags)parent.append(el("p",t("歌詞 ","Lyric ")+(f.line_index+1)+" · "+f.kind+" · "+f.matched));
  }
  window.renderVocalDiagnosis=display;
  const shelfObserver=new IntersectionObserver(entries=>{
    for(const entry of entries){
      if(!entry.isIntersecting)continue;
      const card=entry.target;shelfObserver.unobserve(card);
      const id=card.dataset.vocalTrack;
      api("/tracks/"+encodeURIComponent(id)+"/diagnosis?extended=true").then(report=>{
        if(!card.isConnected || !report.summary || report.parse_status!=="ok")return;
        const panel=el("details"),summary=el("summary",t("譜面診断","Score diagnosis"));
        panel.className="track-vocal-diagnosis";summary.append(measurements(report));panel.append(summary);
        panel.addEventListener("toggle",()=>{
          if(!panel.open || panel.childElementCount>1)return;
          const body=el("div");panel.append(body);display(body,report);
        });
        card.querySelector("audio").before(panel);
      }).catch(()=>{/* The track remains available while its diagnosis is unavailable. */});
    }
  });
  window.observeVocalDiagnoses=()=>{
    shelfObserver.disconnect();
    for(const card of document.querySelectorAll("#tracks article[data-vocal-track]"))shelfObserver.observe(card);
  };
  window.observeVocalDiagnoses();
  function sync(){generation++;result.replaceChildren();host.hidden=form.elements.kind.value!=="generate_vocal";}
  form.addEventListener("input",sync);form.addEventListener("change",sync);sync();
  run.onclick=async()=>{
    const revision=++generation;
    run.disabled=true;
    try{
      const spec=window.compositionSpec(),track=window.compositionSourceTrack;
      const report=await api("/composition/diagnose","POST",{job:spec,track_id:track,extended:true});
      if(revision!==generation)return;
      display(result,report);
      if(!report.summary)return;
      const changes={...report.suggested_changes};
      let revised=spec.score_abc;
      for(const bleed of [...report.vocal_bleeds].reverse()){
        if(bleed.swap && revised.slice(bleed.start_offset,bleed.end_offset)===bleed.swap.before)
          revised=revised.slice(0,bleed.start_offset)+bleed.swap.after+revised.slice(bleed.end_offset);
      }
      if(revised!==spec.score_abc)changes.score_abc=revised;
      if(Object.keys(changes).length){
        const details=el("details");details.append(el("summary",t("自動調整案を確認","Preview suggested adjustments")));
        for(const [key,value] of Object.entries(changes)){
          details.append(el("h4",key),el("p",t("現在","Before")),el("pre",spec[key]),el("p",t("変更後","After")),el("pre",value));
        }
        button(details,t("この差分を下書きに採用","Apply these draft changes"),()=>{
          if(generation!==revision)return;
          for(const [key,value] of Object.entries(changes)){
            const input=form.elements[key];
            if(input.tagName==="SELECT" && ![...input.options].some(o=>o.value===value))input.add(new Option(value,value));
            input.value=value;
          }
          form.dispatchEvent(new Event("input",{bubbles:true}));
        });result.append(details);
      }
      button(result,t("この診断で歌詞を相談","Ask for a lyric revision"),()=>window.askVocalRetune(track));
    }catch(e){if(revision===generation)result.textContent=e.message;}finally{run.disabled=false;}
  };
})();
