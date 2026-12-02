"use strict";
(() => {
  const form=$("#editForm"),panel=$("#vocalLane"),strip=$("#lyricStrip"),editor=$("#blockEditor");
  const notes=$("#vocalLaneStatus"),targets=$("#vocalTargets"),run=$("#retakeBlocks"),chosen=new Set();
  const t=(ja,en)=>document.documentElement.lang==="en"?en:ja;
  let id,report,blocks=[],active,version=0,editVersion=0,timer,gesture,view,redraw,selectRange,busy=false;
  const num=x=>x==null?"—":Number(x.toFixed(3)).toString();
  const sectionName=name=>{
    const [kind,n]=name.split("_"),names={verse:"Aメロ",chorus:"サビ","pre-chorus":"Bメロ",bridge:"ブリッジ",outro:"アウトロ",intro:"イントロ",interlude:"間奏"};
    return t(names[kind]??kind,kind)+" "+n;
  };
  const jobKey=()=>"vocal-retake."+window.atelierServerId;
  function makeButton(parent,label,fn){
    const b=el("button",label);b.type="button";b.onclick=fn;parent.append(b);return b;
  }
  function current(){return blocks.find(b=>b.id===active);}
  const dirty=b=>b.lyrics!==b.original.lyrics || b.start_bar!==b.original.start_bar || b.end_bar!==b.original.end_bar;
  const payload=items=>({track_id:id,input_sha256:report.meta.input_sha256,blocks:items.map(({id,start_bar,end_bar,lyrics})=>({id,start_bar,end_bar,lyrics}))});
  function controls(){
    run.disabled=busy || !!sessionStorage.getItem(jobKey()) || !chosen.size || blocks.some(b=>chosen.has(b.id) && b.error);
    run.textContent=t("選んだブロックを再歌唱","Retake selected blocks")+" ("+chosen.size+")";
  }
  function renderTargets(){
    targets.replaceChildren();
    for(const m of report?.markers??[]){
      const b=makeButton(targets,(m.above_track_density?"◆ ":"◇ ")+sectionName(m.section)+t(" · 耳確認の候補"," · Listen back")+" · "+num(m.density_ratio),()=>toggleMarker(m));
      b.setAttribute("aria-pressed",m.block_ids.every(k=>chosen.has(k)));
      b.title=t("原詞と転写を照合した区間。◆はこの曲の平均より密度が高い候補です。","Aligned transcript differences. ◆ marks density above this take’s mean.");
    }
    controls();
  }
  function toggleMarker(m){
    const remove=m.block_ids.every(k=>chosen.has(k));
    m.block_ids.forEach(k=>remove?chosen.delete(k):chosen.add(k));active=m.block_ids[0];
    selectRange?.(m.start_seconds,m.end_seconds);showEditor();paintStrip();renderTargets();redraw?.();
  }
  function measure(){
    clearTimeout(timer);const stamp=++editVersion,track=id;
    const changed=blocks.filter(dirty);
    blocks.forEach(b=>{if(!dirty(b)){b.error=null;b.measure=null;}});
    if(!changed.length){showMetrics();controls();return;}
    for(const b of changed)b.error=t("計算中","Measuring");
    showMetrics();controls();
    timer=setTimeout(async()=>{
      try{
        const stats=await api("/composition/diagnose-blocks","POST",payload(changed));
        if(stamp!==editVersion || track!==id)return;
        for(const s of stats){const b=blocks.find(x=>x.id===s.id);b.measure=s;b.error=null;}
      }catch(e){if(stamp!==editVersion || track!==id)return;for(const b of changed)b.error=e.message;}
      showMetrics();controls();
    },180);
  }
  function showMetrics(){
    const b=current(),out=$("#blockMetrics");if(!b||!out)return;
    const s=b.measure??b;
    out.textContent=b.error??(t("発音数 ","Attacks ")+(s.capacity??s.note_capacity)+t("　モーラ "," · Morae ")+num(s.mora_count)+t("　密度 "," · Density ")+num(s.density_ratio));
  }
  function position(b,a,z){
    if(!Number.isInteger(a)||!Number.isInteger(z)||a<1||z<a||z>report.summary.total_bars ||
       blocks.some(o=>o!==b && o.start_bar<=z && a<=o.end_bar)){
      notes.textContent=t("他の歌詞に重ならない小節範囲を選んでください。","Choose complete bars that do not overlap another block.");return false;
    }
    b.start_bar=a;b.end_bar=z;notes.textContent="";paintStrip();measure();return true;
  }
  function showEditor(){
    const b=current();editor.replaceChildren();if(!b)return;
    const choose=el("label"),check=el("input");check.type="checkbox";check.checked=chosen.has(b.id);
    check.onchange=()=>{check.checked?chosen.add(b.id):chosen.delete(b.id);paintStrip();renderTargets();redraw?.();};
    choose.append(check,document.createTextNode(t(" このブロックを再歌唱対象にする"," Include in retake")));editor.append(choose);
    const label=el("label",sectionName(b.section)+t(" の歌詞"," lyrics")),words=el("textarea");words.rows=3;words.value=b.lyrics;
    words.oninput=()=>{b.lyrics=words.value;measure();paintStrip();};label.append(words);editor.append(label);
    const range=el("div");range.className="pair";
    for(const [key,text] of [["start_bar",t("開始小節","First bar")],["end_bar",t("終了小節","Last bar")]]){
      const l=el("label",text),n=el("input");n.type="number";n.min=1;n.max=report.summary.total_bars;n.value=b[key];
      n.onchange=()=>{position(b,key==="start_bar"?+n.value:b.start_bar,key==="end_bar"?+n.value:b.end_bar);n.value=b[key];};
      l.append(n);range.append(l);
    }
    editor.append(range);const output=el("output");output.id="blockMetrics";editor.append(output);showMetrics();
  }
  function paintStrip(){
    strip.replaceChildren();if(!report||!view||view.end<=view.start)return;
    const sec=report.bar_seconds, width=view.end-view.start;
    function place(node,a,z){const left=Math.max(view.start,a),right=Math.min(view.end,z);if(right<=left)return false;
      node.style.left=(left-view.start)/width*100+"%";node.style.width=(right-left)/width*100+"%";strip.append(node);return true;}
    const ordered=[...blocks].sort((a,b)=>a.start_bar-b.start_bar);let cursor=1;
    function gap(a,b){
      const unknown=bar=>report.unplaced_lines.length>0 &&
        !blocks.some(x=>x.original.start_bar<=bar && bar<=x.original.end_bar) &&
        report.sections.some(s=>s.alignment==="unaligned" && s.total_capacity>0 && s.start_bar<=bar && bar<=s.end_bar);
      for(let start=a;start<=b;){
        const unresolved=unknown(start);let next=start+1;
        while(next<=b && unknown(next)===unresolved)next++;
        const node=el("span",unresolved?t("未割当","Unassigned"):t("無歌唱","No vocals"));
        node.className="lyric-gap";place(node,(start-1)*sec,(next-1)*sec);start=next;
      }
    }
    for(const b of ordered){
      gap(cursor,b.start_bar-1);cursor=b.end_bar+1;
      const node=el("button",b.lyrics||t("無歌唱","No vocals"));node.type="button";node.className="lyric-block";node.dataset.chosen=chosen.has(b.id);
      node.setAttribute("aria-pressed",active===b.id);node.title=b.section+" · "+b.start_bar+"–"+b.end_bar+" · "+b.lyrics;
      if(!place(node,(b.start_bar-1)*sec,b.end_bar*sec))continue;
      node.onclick=()=>{active=b.id;notes.textContent="";showEditor();paintStrip();};
      node.onpointerdown=e=>{
        if(e.button!==0)return;const rect=node.getBoundingClientRect();const near=e.clientX-rect.left;
        gesture={b,x:e.clientX,first:b.start_bar,last:b.end_bar,edge:rect.width>20 && near<7?"first":rect.right-e.clientX<7?"last":"move"};
        node.setPointerCapture(e.pointerId);
      };
      node.onpointerup=e=>{
        if(!gesture)return;const g=gesture;gesture=null;active=b.id;notes.textContent="";
        const d=Math.round((e.clientX-g.x)/strip.clientWidth*width/sec);
        if(d)position(b,g.edge==="last"?g.first:g.first+d,g.edge==="first"?g.last:g.last+d);
        showEditor();paintStrip();
      };
      node.onpointercancel=()=>{gesture=null;};
    }
    gap(cursor,report.summary.total_bars);
  }
  async function load(track,range,draw,useScoreGrid){
    const rev=++version;++editVersion;clearTimeout(timer);id=track;report=null;blocks=[];chosen.clear();active=null;
    selectRange=range;redraw=draw;panel.hidden=true;targets.replaceChildren();strip.replaceChildren();editor.replaceChildren();notes.textContent="";controls();
    $("#waveDiagnosis").replaceChildren();$("#unplacedLyrics").textContent="";
    if(!track)return;
    try{
      const r=await api("/tracks/"+encodeURIComponent(track)+"/diagnosis?extended=true");
      if(rev!==version || !r.summary)return;
      const tr=tracks.find(t=>t.id===track);
      report=r;useScoreGrid?.(r.summary);blocks=(r.lyric_blocks??[]).map(b=>({...b,original:{...b}}));panel.hidden=false;
      $("#unplacedLyrics").textContent=(r.unplaced_lines??[]).map(l=>l.original).join("\n");
      $("#unplacedLyrics").parentElement.hidden=!r.unplaced_lines?.length;
      window.renderVocalDiagnosis?.($("#waveDiagnosis"),r);
      if(tr?.provenance?.retake_review?.state==="listen"){
        notes.textContent=t("分離・ミックスの試聴候補があります。","The isolated vocal mix needs listening.");
        const audio=el("audio");audio.controls=true;audio.src="/tracks/"+encodeURIComponent(track)+"/materials/retake-audition.wav";$("#waveDiagnosis").prepend(audio);
      }
      paintStrip();renderTargets();draw?.();
    }catch(e){if(rev===version){notes.textContent=e.message;panel.hidden=false;}}
  }
  run.onclick=async()=>{
    if(busy || !chosen.size)return;busy=true;controls();const source=id;
    try{
      const job=await api("/tracks/"+encodeURIComponent(source)+"/section-retake","POST",payload(blocks.filter(b=>chosen.has(b.id))));
      sessionStorage.setItem(jobKey(),JSON.stringify({source,job:job.id}));notes.textContent=t("新しいテイクを生成中です。","Generating a new take.");
    }catch(e){notes.textContent=e.message;}finally{busy=false;controls();}
  };
  let polling=false;
  setInterval(async()=>{
    const entry=sessionStorage.getItem(jobKey());if(!entry||polling)return;polling=true;
    try{
      const p=JSON.parse(entry),job=await api("/jobs/"+p.job);
      if(job.state==="done" && job.track){
        if(sessionStorage.getItem(jobKey())!==entry)return;
        await refresh();
        if(id===p.source && !$("#edit").hidden){
          const picker=form.elements.source;if(![...picker.options].some(o=>o.value===job.track))return;
          picker.value=job.track;picker.dispatchEvent(new Event("change"));
        }
        sessionStorage.removeItem(jobKey());
      }else if(["failed","cancelled"].includes(job.state)){notes.textContent=job.detail;sessionStorage.removeItem(jobKey());}
    }catch(e){notes.textContent=e.message;}finally{polling=false;controls();}
  },2400);
  window.vocalLane={load,controls,setView(v){view=v;paintStrip();},
    draw(ctx,x,h){for(const m of report?.markers??[]){ctx.fillStyle=m.block_ids.some(k=>chosen.has(k))?"#ecbd62":m.above_track_density?"#b284dc":"#75b1cf";
      ctx.fillRect(x(m.start_seconds),h-30,Math.max(1,x(m.end_seconds)-x(m.start_seconds)),6);}},
    pick(time){const m=report?.markers?.find(m=>m.start_seconds<=time && time<m.end_seconds);if(m)toggleMarker(m);return !!m;}};
})();
