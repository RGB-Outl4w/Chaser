const $=s=>document.querySelector(s), $$=s=>Array.from(document.querySelectorAll(s))
const colors=['#ff9657','#66dbb9','#baa5ff','#79b9fa']
const icons=['M2 16a10 10 0 1 1 20 0M12 14l5-6 M10 15h4','M1 12h5l4-9 4 18 4-9h5','M4 20V9m5 11V4m5 16v-7m5 7V7','M4 5h16v14H4z M8 9h8v6H8z M8 2v3m4-3v3m4-3v3M8 19v3m4-3v3m4-3v3M1 9h3m-3 6h3m16-6h3m-3 6h3']
const titles={overview:'Performance overview',runs:'Test runs',compare:'Compare runs',trends:'Performance trends',fidelity:'Visual fidelity',roadmap:'Optimization roadmap'}
const label=k=>({gpu_wait:'CPU wait for submission or GPU',pipeline_wait:'Pipeline wait · workers',thin_wait:'Command list wait',pre_prep:'Before preparation',heapfeed:'Heap uploads',dlssfg:'DLSS Frame Generation',plan_sweep:'Planning & sweep',read:'Texture reads',drain:'Upload & remap',slots:'Descriptor slots',mips:'Mip uploads'}[k]||k[0].toUpperCase()+k.slice(1).replaceAll('_',' '))
const clock=t=>Math.floor(t/60)+':'+String(Math.floor(t%60)).padStart(2,'0')
const time=id=>id.slice(9,15).match(/../g).join(':')
const date=id=>new Date(+id.slice(0,4),+id.slice(4,6)-1,+id.slice(6,8)).toLocaleDateString('en-GB',{month:'short',day:'numeric'})
const pretty=id=>date(id)+' · '+time(id)
const show=(n,p=1)=>Number.isFinite(n)?n.toFixed(p):'—'
const peak=(arr,key)=>arr.length?Math.max(...arr.map(w=>w[key])):null
const log=r=>'../logs/'+r.id+(r.portable?'-chaser-portable':'-chaser')+'-Play.log'
const esc=s=>s.replaceAll('&','&amp;').replaceAll('<','&lt;').replaceAll('"','&quot;')
let data,run,first,second,mode=5,section,sort='new',filter='',listLimit=20
let trim=0
function replayRange(r){
 const {start,end,frames}=r.replay
 return {...r,windows:r.windows.slice(start+1,end+1),boundary:r.windows[start],stalls:r.stalls.filter(s=>frames.includes(s[0]))}
}
function interval(r){
 if(trim===2)return r.replay?replayRange(r):r
 const start=r.windows.findIndex(w=>w[1]>=2450)
 if(!trim||start<1)return r
 const boundary=r.windows[start-1]
 return {...r,windows:r.windows.slice(start),boundary,stalls:r.stalls.filter(s=>s[0]>boundary[1])}
}
function rangeSwitch(replay=run.replay){
 const choices=['Full run','After ~2,400 frames']
 if(replay)choices.push('3D +55–201 s')
 const current=trim<choices.length?trim:0
 return `<div class="switch">${choices.map((name,i)=>`<button data-trim="${i}" class="${current===i?'active':''}">${name}</button>`).join('')}</div>`
}
function comparable(a,b,{varyBlock=false}={}){
 if(!!a.portable!==!!b.portable)return false
 if(!!a.trimCardSpares!==!!b.trimCardSpares||!!a.slabUnlock!==!!b.slabUnlock)return false
 if(!!a.detileReuse!==!!b.detileReuse)return false
 if(!!a.scratchTiers!==!!b.scratchTiers||!!a.indirectPool!==!!b.indirectPool)return false
 if(!varyBlock&&a.textureBlock!==b.textureBlock)return false
 if(a.reflex!==b.reflex||a.submitAhead!==b.submitAhead||a.storageWorkers!==b.storageWorkers)return false
 if(a.mipBias!==b.mipBias||a.negateJitter!==b.negateJitter||a.preset!==b.preset)return false
 if(a.sharpen?.join()!==b.sharpen?.join()||a.water?.enabled!==b.water?.enabled)return false
 if((a.portwatch||b.portwatch)&&!(a.localMatch&&b.localMatch&&a.replay&&b.replay))return false
 return a.size===b.size&&a.output===b.output&&a.rt===b.rt&&a.dof===b.dof&&
  !!a.fg===!!b.fg&&(a.fgSetting??0)===(b.fgSetting??0)&&a.portwatch===b.portwatch
}
const streamingTarget=r=>r.streamTarget?r.streamTarget+(r.streamOverride?' manual':' auto'):'—'
function listPolicy(r){
 return [r.earlyPriority?'Early priority':'',r.largestFirst?'Largest first':'',r.thinTrace?'List trace':''].filter(Boolean).join(' · ')
}
function graphicsLabel(r){
 return [(r.size||'Startup')+(r.output?' → '+r.output:''),r.rt?'RT '+(r.rt==='Hardware'?'on':'off'):'',
  r.portable?'Portable':'',r.dlaa?'DLAA':'',
  r.water?.enabled&&r.water.targets===0?'No isolated water targets':'',
  r.dof===false?'DOF off':'',r.sharpen?.join(' '),r.water?.enabled===false?'Water isolation off':'',
  r.mipBias?'Mip '+r.mipBias:'',r.preset?'Preset '+r.preset:'',r.negateJitter?'Inverted jitter':'',
  r.reflex?'Reflex '+r.reflex:'',r.submitAhead?'Submit ahead':'',
  r.storageWorkers?r.storageWorkers+' storage workers':'',
  listPolicy(r),
  r.zlibRecycle?'Zlib buffer recycling':'',
  r.rampCache==='1'?'Ramp cache':r.rampChecks?'Ramp verification':'',
  r.heapIndex?'Parallel buffer index':'',
  r.heapProbe?'Heap trace':'',r.trimCardSpares?'Trim card spares':'',r.slabUnlock?'Off-lock slab release':'',
  r.streamProbe?'Streaming trace':'',r.detileReuse?'Frame-aware detile':'',
  r.bindingProbe?'Binding eligibility trace':'',
  r.temporalGI?'Temporal GI '+r.temporalGI:'',
  r.rtLifetime?'RT lifetime':'',
  r.warpCoverage?'Warp coverage':'',
  r.scratchTiers?'Tiered scratch':'',
  r.indirectPool?'Reused indirect buffers':'',
  r.primeScratch?'Startup scratch':'',r.primeBuffers?'Startup buffers':'',r.primeAllocators?'Startup allocators':'',
  r.primeTargets?'Startup target heaps':'',
  r.parallelTextures?'Parallel entry textures':'',
  r.transfers?'Stream transfer overlap':'',
  r.compactBudget&&!r.transfers?'Time-limited texture compaction':'',
  r.fedGrid?'Fed heap RGB32 alignment':'',
  r.relayReuse?'Relay buffer reuse':'',
  r.sunPairs?'Paired tiled sun shadows':'',
  r.tryMipTrim&&!r.transfers?'Deferred mip maintenance':'',
  r.mipPages?'Demand-zero mip reads':'',
  r.earlyTrim?'Forecast retirement':'',
  r.adaptive?'Phase 12 shadow run':'',
  r.observer?'Observer shadow run':'',
  r.textureBlock&&r.textureBlock!==128?r.textureBlock+' MiB blocks':'',
  r.frameStages?.length?'Stage trace':'',
  r.fg?'FG measured':r.fgSetting===0?'FG off':'',r.streamOverride?'Stream '+r.streamTarget+' MiB':''].filter(Boolean).join(' · ')
}
function receive(next){
 if(data && JSON.stringify(data)===JSON.stringify(next))return
 const latest=d=>d?.runs.find(r=>!r.diagnostics&&(!r.portwatch||(r.localMatch&&r.replay)))||d?.runs[0]
 const prev=latest(data)?.id
 data=next
 const byId=id=>data.runs.find(r=>r.id===id)
 run=(run?.id!==prev && byId(run?.id))||byId(new URLSearchParams(location.search).get('run'))||latest(data)
 second=byId(second?.id)||run
 first=byId(first?.id)||data.runs.find(r=>r.replay&&!r.diagnostics&&r.id!==second.id&&comparable(r,second))||second
 $('#count').textContent=data.runs.length+' local runs'
 render()
}
function stats(r){
 const a=r.boundary||r.windows[0], b=r.windows.at(-1), seconds=b[0]-a[0]
 let duration=0,count=0,skipped=0,prev=a
 for(const w of r.windows){
  if(w===a)continue
  if(w[6]==null)skipped++
  else{duration+=w[0]-prev[0];count+=w[1]-prev[1]}
  prev=w
 }
 return {fps:duration>0?count/duration:null,skipped,seconds,frames:b[1]-(r.boundary?.[1]||0),max:peak(r.windows,5),p99:peak(r.windows,4),p95:peak(r.windows,3),late:r.windows.filter(w=>w[5]>50).length}
}
function select(id,value){
 return `<select id="${id}" aria-label="Select ${id}">${data.runs.map(r=>`<option value="${r.id}" ${value.id===r.id?'selected':''}>${pretty(r.id)} · ${graphicsLabel(r)}</option>`).join('')}</select>`
}
function spark(values,i){
 if(values.length<2)return ''
 const hi=Math.max(...values),lo=Math.min(...values)
 const pts=values.map((v,k)=>(k*100/(values.length-1)).toFixed(1)+','+(33-28*(v-lo)/(hi-lo||1)).toFixed(1)).join(' ')
 return `<svg class="spark" viewBox="0 0 100 40" preserveAspectRatio="none" aria-hidden="true"><defs><linearGradient id="sp${i}" x2="0" y2="1"><stop stop-color="${colors[i]}" stop-opacity=".32"/><stop offset="1" stop-color="${colors[i]}" stop-opacity="0"/></linearGradient></defs><polygon points="0,40 ${pts} 100,40" fill="url(#sp${i})"/><polyline points="${pts}" stroke="${colors[i]}" stroke-width="1.7" fill="none"/></svg>`
}
function cards(r){
 const x=stats(r),arr=k=>r.windows.map(w=>w[k]).filter(Number.isFinite)
 return `<div class="metrics">${[
 ['Rendered FPS',show(x.fps,2),'fps',x.skipped?x.skipped+' invalid timing '+(x.skipped===1?'window':'windows')+' omitted':r.boundary?show(x.seconds)+' seconds sampled':r.fg?show(r.fg[0],2)+' presented FPS':'30 FPS reference',arr(6)],
 ['Worst p99',show(x.p99),'ms','Across '+r.windows.length+' windows',arr(4)],
 ['Longest frame',show(x.max),'ms',x.late+' windows over 50 ms',arr(5)],
 ['Peak GPU memory',show(r.gpu?r.gpu/1024:null,2),'GiB',r.boundary?'Full session':'8 GB dedicated VRAM',r.gpuTrend||[]]
 ].map(([name,value,unit,sub,points],i)=>`<article class="metric" style="--accent:${colors[i]}"><div><span class="symbol"><svg viewBox="0 0 24 24" width="17" height="17"><path stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" fill="none" d="${icons[i]}"/></svg></span>${name}</div><strong>${value} <span>${unit}</span></strong><small>${sub}</small>${spark(points,i)}</article>`).join('')}</div>`
}
function graph(){
 const el=$('.plot')
 if(!el)return
 const w=interval(run).windows,W=Math.max(260,el.clientWidth),H=235,base=H-24,l=42,right=W-10
 const max=peak(w,mode),high= Math.max(50,Math.ceil(max/Math.pow(10,Math.floor(Math.log10(max||1))))*Math.pow(10,Math.floor(Math.log10(max||1))))
 const x=i=>l+(right-l)*(i/Math.max(1,w.length-1)),y=v=>base-(base-16)*v/high
 const line=k=>w.map((p,i)=>(i?'L':'M')+x(i).toFixed(2)+' '+y(p[k]).toFixed(2)).join('')
 const stroke=(k,color)=>`<path d="${line(k)}" stroke="${color}" fill="none" stroke-width="2.2" stroke-linejoin="round"/>`
 const imax=w.findIndex(p=>p[mode]===max)
 let grid=''
 for(let i=0;i<5;i++){
  const n=high*i/4,at=y(n)
  grid+=`<path d="M${l} ${at}H${right}" stroke="#303640" stroke-dasharray="3 5"/><text x="${l-9}" text-anchor="end" y="${at+4}">${+n.toFixed(1)}</text>`
 }
 const ticks=Math.min(w.length,Math.max(2,Math.floor(W/85)))
 for(let i=0;i<ticks;i++){
  const j=Math.round(i*(w.length-1)/Math.max(1,ticks-1))
  grid+=`<text x="${x(j)}" y="${H-3}" text-anchor="${i===0?'start':i===ticks-1?'end':'middle'}">${clock(w[j][0])}</text>`
 }
 el.innerHTML=`<svg role="img" aria-label="Frame time in milliseconds over elapsed minutes and seconds" viewBox="0 0 ${W} ${H}"><defs><linearGradient id="area" x2="0" y2="1"><stop stop-color="#fc9350" stop-opacity=".34"/><stop offset="1" stop-color="#fc9350" stop-opacity=".01"/></linearGradient></defs>${grid}
 <path d="M${l} ${y(33.333)}H${right}" stroke="#a9b0ba" stroke-dasharray="6 6" opacity=".8"/>
 <path d="${line(mode)}L${x(w.length-1)} ${base}H${l}Z" fill="url(#area)"/>${stroke(mode,colors[0])}${stroke(2,colors[1])}
 <circle r="5" cx="${x(imax)}" cy="${y(max)}" fill="#ff985a" stroke="#191d23" stroke-width="2"/>
 <g id="cursor" visibility="hidden"><path d="M0 10V${base}" stroke="#888e99"/><circle fill="#ff985a" r="4"/></g></svg><div class="tip" hidden></div>`
 let k=imax
 function mark(i){
  k=Math.max(0,Math.min(w.length-1,i))
  const p=w[k],tip=$('.tip'),cursor=$('#cursor')
  cursor.setAttribute('visibility','visible');cursor.setAttribute('transform','translate('+x(k)+' 0)')
  cursor.querySelector('circle').setAttribute('cy',y(p[mode]))
  tip.hidden=false;tip.style.left=Math.max(0,Math.min(W-155,x(k)+(x(k)>W/2?-155:10)))+'px'
  tip.innerHTML=`<b>${clock(p[0])} · #${p[1]}</b><br>Median ${p[2]} ms<br>p99 ${p[4]} ms<br>Max ${p[5]} ms<br>${show(p[6],2)} FPS`
 }
 el.onpointermove=e=>mark(Math.round((e.clientX-el.getBoundingClientRect().left-l)/(right-l)*(w.length-1)))
 el.onfocus=()=>mark(k)
 el.onkeydown=e=>{if(['ArrowLeft','ArrowRight'].includes(e.key)){mark(k+(e.key==='ArrowRight'?1:-1));e.preventDefault()}}
 el.onpointerleave=el.onblur=()=>{$('.tip').hidden=true;$('#cursor').setAttribute('visibility','hidden')}
}
function stallRows(rows){
 return rows.map(([id,ms,draws],i)=>`<button class="stall" data-stall="${i}"><span>Frame #${id}<small>${draws.toLocaleString('en-US')} draws</small></span><strong>${show(ms)} ms &nbsp;›</strong></button>`).join('')
}
function stalls(run){
 return `<aside class="panel"><div class="between"><h2>Longest frames</h2><span class="tag">≥ 66 ms</span></div><div class="stalls">${stallRows(run.stalls.slice(0,4))||'<p class="info">No individual slow frames recorded.</p>'}</div><div class="between"><a class="link" href="${log(run)}">Open source log ↗</a>${run.stalls.length>4?`<button id="all-stalls">View ${run.stalls.length} frames</button>`:''}</div></aside>`
}
function modal(content){
 const d=document.createElement('dialog')
 d.className='dialog'
 d.innerHTML=content
 document.body.append(d)
 d.showModal()
 d.querySelector('button').onclick=()=>d.close()
 d.onclose=()=>d.remove()
 return d
}
function allStalls(){
 const selected=interval(run)
 const d=modal(`<div class="between"><h2>Longest frames · ${time(run.id)}</h2><button aria-label="Close">×</button></div><div class="stalls">${stallRows(selected.stalls)}</div>`)
 d.onclick=e=>{
  const b=e.target.closest('[data-stall]')
  if(b)inspect(+b.dataset.stall,selected)
 }
}
function traceInfo(trace,samples){
 if(!trace)return ''
 const [elapsed,cpu,gpu,reads,writes,pages]=trace
 return `<h3 class="break">System samples · ${elapsed} ms</h3>
 <p>CPU ${cpu} ms across threads · GPU 3D ${gpu} ms<br>Process I/O · ${show(reads/1048576,2)} MiB read · ${show(writes/1048576,2)} MiB written<br>${pages} pages read into memory system-wide</p>
 <p class="info">Totals cover whole sampling intervals overlapping the frame. They can include neighboring work. GPU counters can update in bursts and exceed the sample duration. Process I/O includes cached reads and writes.</p>
 ${samples?`<details><summary>Inspect ${samples.length} sampling interval${samples.length===1?'':'s'}</summary>
 <p class="info">End times are relative to the end of the frame. All times are in milliseconds. Reads and writes are in MiB.</p>
 <div class="scroll"><table><thead><tr><th>End</th><th>Span</th><th>CPU</th><th>3D</th><th>Read</th><th>Write</th><th>Pages in</th></tr></thead>
 <tbody>${samples.map(([end,span,cpu,gpu,read,write,pages])=>`<tr><td>${end>0?'+':''}${end}</td><td>${span}</td><td>${cpu}</td><td>${gpu}</td><td>${show(read/1048576,2)}</td><td>${show(write/1048576,2)}</td><td>${pages}</td></tr>`).join('')}</tbody></table></div></details>`:''}`
}
function frameLanes(t){
 if(!t?.lead||!t.interval)return ''
 const phases=[['Wake to flip',t.to_flip],['Handoff',t.handoff],['To origin',t.to_origin],
               ['Origin to present',t.origin_to_present],['Present',t.show]]
 if(!phases.every(p=>Number.isFinite(p[1]))||Math.abs(phases.reduce((v,p)=>v+p[1],0)-t.lead)>.1)return ''
 const width=Math.max(t.lead,t.interval),wake=width-t.lead
 const lane=(name,at,n,color)=>`<div class="lane"><span>${name}</span><div><i style="left:${at/width*100}%;width:${n/width*100}%;background:${color}"></i></div><b>${show(n,2)}</b></div>`
 let pos=wake
 const rows=phases.map(([name,value],i)=>{
  const bar=lane(name,pos,value,colors[i%4])
  pos+=value
  return bar
 }).join('')
 return `<h3 class="break">Frame timeline · ms</h3><div class="lanes">
 ${lane('Present interval',width-t.interval,t.interval,'#ecedf2')}
 ${rows}${t.simulation!=null&&t.simulation<=t.lead?lane('Simulation',wake,t.simulation,colors[2]):''}</div>
 <p class="info">All lanes share a scale from −${show(width)} ms to presentation. Simulation overlaps the render stages. The tick can start before the previous present.</p>`
}
function listLanes(ops,ms){
 if(!ops||!ms)return ''
 const rows=ops.map(([end,duration,op,worker])=>{
  const start=Math.max(-ms,end-duration)
  const who=worker.replace('larp-list-','W')
  const name=op.toLowerCase().replaceAll('_',' ')
  const color=colors[(parseInt(who.slice(1))||0)%colors.length]
  return `<div class="lane" title="${worker} · ${show(end-duration,2)} to ${show(end,2)} ms"><span>${who} · ${name}</span><div><i style="left:${(1+start/ms)*100}%;width:${100*(end-start)/ms}%;background:${color}"></i></div><b>${show(duration,1)}</b></div>`
 }).join('')
 return `<details><summary>Slow command-list operations · ${ops.length} shown</summary><div class="list-ops">${rows}</div>
 <p class="info">Up to 24 longest traced operations finishing in this frame. W labels identify workers. Positions use log timestamps from −${show(ms)} ms to frame end. Bars clip at the left edge. Numbers show full elapsed ms, including waits. Workers can overlap.</p></details>`
}
function inspect(i,run){
 const [id,ms,draws,times,stages,trace,samples]=run.stalls[i]
 const batch=run.mipBatches?.[id]
 const buffers=run.bufferBatches?.[id]
 const bars=(name,values)=>`<h3 class="break">${name}</h3>${Object.entries(values).sort((a,b)=>b[1]-a[1]).map(([k,v])=>`<div class="measure">${label(k)}<span>${show(v,2)} ms</span><i style="--bar:${Math.min(100,v/ms*100)}%"></i></div>`).join('')}`
 modal(`<div class="between"><h2>Frame #${id} · ${ms} ms</h2><button aria-label="Close">×</button></div><p>${pretty(run.id)} · ${draws} draws</p>
 ${frameLanes(stages['frame stages'])}
 ${buffers?`<p class="info">Buffer table · ${buffers.slots.toLocaleString('en-US')} slots · ${buffers.overlapped?'Index updates overlapped descriptor reads':'Serial updates'}. The visit time includes index maintenance and worker synchronization.</p>`:''}
 ${listLanes(run.listOps?.[id],ms)}
 ${bars('Frame counters',times)}
 ${run.waitKinds?.[id]?bars('Longest wait by pipeline type',run.waitKinds[id]):''}
 ${batch?.uploads!=null?`<p class="info">Mip submission #${batch.number??'—'} · ${batch.uploads} uploads · ${batch.unique??'—'} distinct upload buffers. Recording includes list closing and any immediate submission.</p>`:''}
 ${Object.entries(stages).map(([name,value])=>bars(label(name),value)).join('')}
 ${traceInfo(trace,samples)}
 <p class="info">Timings can overlap. Pipeline waits sum parallel workers. Each group shows its longest event for this frame. Groups can come from different submissions.</p><a class="link" href="${log(run)}">Read the full log ↗</a>`)
}
function table(rows){
 return `<div class="scroll"><table><thead><tr>${['Test run','DLSS input','Rendered FPS','Presented FPS','Longest','Peak GPU','Errors','Log'].map(x=>'<th>'+x+'</th>').join('')}</tr></thead><tbody>${rows.map(r=>{
  const x=stats(r)
  return `<tr><td><button data-run="${r.id}">${pretty(r.id)} ${r.portwatch?'· 4K test':r.diagnostics?'· Trace':''}</button></td><td>${r.size||'—'}</td><td>${show(x.fps,2)}</td><td>${show(r.fg?.[0],2)}</td><td>${x.max} ms</td><td>${show(r.gpu?r.gpu/1024:null,2)}</td><td><span class="state ${r.errors?'warn':''}">${r.errors}</span></td><td><a href="${log(r)}" aria-label="Read log ${time(r.id)}">↗</a></td></tr>`
 }).join('')}</tbody></table></div>`
}
function cacheGrowth(r){
 const s=r.storage
 return (s?.['data.bin']+s?.['index.bin'])/1048576
}
function hitchPanel(r){
 const h=r.replayHitches
 if(!h)return ''
 const rows=h.worst.map(([t,v])=>`<tr><td>+${show(t,2)} s</td>${['dt','prep','thin_wait','gpu_wait','reflex','frame_wait','present'].map(k=>`<td>${show(v[k])}</td>`).join('')}</tr>`).join('')
 return `<section class="panel"><div class="between"><h2>3D range · Frame pacing</h2><small>${h.count} intervals ≥ ${r.hitchMs} ms</small></div>
 ${rows?`<div class="scroll"><table><thead><tr><th>Since DLSS</th><th>Total · ms</th><th>Prep</th><th>List wait</th><th>CPU wait for submission or GPU</th><th>Reflex</th><th>Frame wait</th><th>Present</th></tr></thead><tbody>${rows}</tbody></table></div>
 <p class="info">Up to six longest logged intervals in complete 3D windows. All counters are in milliseconds and can overlap. Individual frame IDs are recorded separately at 66 ms.</p>`:'<p class="info">No threshold crossings logged in the measured 3D windows.</p>'}</section>`
}
function stagePanel(r){
 if(!r.frameStages?.length)return ''
 const sample=r.updateSample
 const all=r.frameStages.filter(s=>s.at>=55&&s.at<=201)
 const focus=all.filter(s=>s.at>=117&&s.at<=128)
 const frames=(focus.length?focus:all).sort((a,b)=>b.interval-a.interval).slice(0,12)
 if(!frames.length)return ''
 const activity=frames.some(s=>s.cpu!=null||s.poll!=null)
 const cols={interval:'Total',sleep:'Reflex',simulation:'Simulation',to_flip:'To flip',
  ...(activity?{cpu:'CPU ≈',poll:'Sleep'}:{}),handoff:'Handoff',to_origin:'To origin',
  origin_to_present:'Submission',gap:'Max gap',execute:'Max call',list:'Max list',show:'Present'}
 const rows=frames.map(s=>`<tr><td>#${s.frame}</td><td>+${show(s.at,2)} s</td>${Object.keys(cols).map(k=>`<td>${show(s[k])}</td>`).join('')}</tr>`)
 return `<section class="panel"><div class="between"><h2>Frame stages · ${focus.length?'117–128 s':'55–201 s'}</h2><small>Diagnostic · ms</small></div>
 <div class="scroll"><table><thead><tr><th>Frame</th><th>Since DLSS</th>${Object.values(cols).map(c=>`<th>${c}</th>`).join('')}</tr></thead><tbody>${rows.join('')}</tbody></table></div>
 ${sample?`<p class="info">Stack snapshot triggered at +${show(sample.at_ms/1000,3)} s · Update thread ${sample.thread} · Tick ${sample.tick} · ${show(sample.elapsed_us/1000,1)} ms before sampling. The snapshot can extend the stall.</p>`:''}
 ${!r.replay?`<p class="info">Partial replay · ${r.storage?.memoryStop||'Incomplete timing range'}. Excluded from benchmarks.</p>`:''}
 <p class="info">Longest traced presents ≥40 ms. Simulation includes time up to the heap flip. Handoff runs from flip to render posting. The origin event starts submission. Max gap measures spacing between queue calls, including any waits. Max list measures recording lifetime across threads. Stages overlap and missing markers show as —.</p>
 ${activity?'<p class="info">CPU and Sleep cover only the update thread before the flip. Windows CPU accounting is coarse and may exceed elapsed time. Sleep measures title Sleep calls and excludes other waits.</p>':''}</section>`
}
function memoryPanel(r){
 const s=r.storage
 const trend=r.memoryChange
 if(!s?.seconds&&!trend)return ''
 const change=trend?`<p class="info">30-second medians · ${clock(trend.start)}–${clock(trend.start+30)} vs ${clock(trend.end-30)}–${clock(trend.end)} · Private ${trend.private>0?'+':''}${trend.private} MiB · Dedicated GPU ${trend.gpu>0?'+':''}${trend.gpu} MiB. Compare the same scene before judging growth.</p>`:''
 if(!s?.seconds)return `<section class="panel"><h2>Memory change</h2>${change}</section>`
 const drives=Object.keys(s).filter(k=>k.startsWith('disk ')).sort()
 const limit=r.cacheLimits
 const reuse=r.inflateTotals
 const buffers=r.buffersReused
 const burst=r.driveBurst
 return `<section class="panel"><div class="between"><h2>Phase 3 · Memory and SSD</h2><small>${pretty(r.id)} · ${show(s.seconds)} s</small></div>
 ${change}
 ${s.memoryStop?`<p class="info">Guarded memory check · ${s.memoryStop}</p>`:''}
 ${r.workingPeak!=null?`<p class="info">Chaser resident RAM · ${show(r.workingPeak/1024,2)} GiB sampled peak${r.ram!=null?' · Private commit peak '+show(r.ram/1024,2)+' GiB':''}${s.launchRamMiB!=null?' · System RAM available at launch '+show(s.launchRamMiB/1024,2)+' GiB':''}</p>`:''}
 ${burst?`<p class="info">Largest sampled write interval · ${clock(burst.start)}–${clock(burst.end)} after launch · All drives ${show(burst.bytes/1048576,2)} MiB · Chaser I/O ${show(burst.process/1048576,3)} MiB · ${burst.pages} system pages out. Timing alone cannot identify the writer.</p>`:''}
 ${r.inflateMiB!=null?`<p class="info">RAM limits · ${r.inflateMiB} MiB decoded zlib · ${r.arenaMiB??'—'} MiB retained arena pages${reuse?' · '+reuse[1]+' hits in '+reuse[0]+' requests · '+reuse[2]+' MiB reused through the last 1,024-request report':''}</p>`:''}
 ${r.zlibRecycle?`<p class="info">Zlib buffer recycling · ${buffers?buffers[0]+' allocations reused · '+buffers[1]+' MiB cumulative capacity. These blocks still required decompression.':'No counts reported.'}</p>`:''}
 ${r.rampChecks?`<p class="info">Color ramps · ${r.rampChecks[1]} identical · ${r.rampChecks[2]} mismatched · ${r.rampChecks[0]-r.rampChecks[1]-r.rampChecks[2]} uncached. Original readback used for verification.</p>`:r.rampCache==='1'?`<p class="info">Color ramp cache · ${r.rampHits?'At least '+r.rampHits+' reads served from CPU memory':'No hits reported'}</p>`:''}
 <div class="scroll"><table><thead><tr><th>Chaser I/O · ${r.ioFinal?'at exit':'sampled'}</th><th>Cache growth</th>${drives.map(k=>`<th>${esc(k.slice(5))} · all apps</th>`).join('')}<th>Pages out · system</th><th>RAM available · min</th><th>Commit free · min</th></tr></thead>
 <tbody><tr><td>${show(r.ioBytes/1048576,2)} MiB</td><td>${show(cacheGrowth(r),3)} MiB</td>${drives.map(k=>`<td>${show(s[k]/1048576,2)} MiB</td>`).join('')}<td>${s.pagesOut??'—'}</td><td>${show(r.ramFree/1024,2)} GiB</td><td>${show(r.commitFree/1024,2)} GiB</td></tr></tbody></table></div>
 ${limit?`<p class="info">Decoded textures · ${show(limit[1]/1048576,0)} MiB queue · ${limit[0]>Number.MAX_SAFE_INTEGER?'Unlimited':show(limit[0]/1048576,0)+' MiB'} per launch${r.cacheLimited?' · Append limit reached':''}</p>`:''}
 ${r.textureBlock?`<p class="info">Texture heap base block · ${r.textureBlock} MiB${r.keptMipsMiB!=null?' · Inactive texture limit · '+r.keptMipsMiB+' MiB':''}</p>`:''}
 ${r.compaction?`<p class="info">GPU reports every 900 frames · Peak inactive textures ${r.compaction.kept_mb} MiB · Moved ${r.compaction.moved_mb} MiB · Moves without room ${r.compaction.no_room} · Peak pressure level ${r.compaction.level}</p>`:''}
 <p class="info">Process writes include buffered and non-disk I/O ${r.ioFinal?'through process exit':'through the last sample and can miss shutdown writes'}. Cache growth covers the decoded data and index files. Drive counters include all apps between launch and exit. These figures overlap and cannot measure SSD wear.</p></section>`
}
function posePanel(p,route){
 if(!p)return ''
 const deg=n=>show(n/1e6,4)
 const variants=(p.turn||p).forecasts
 const names={step:'Last rotation',poll:'Poll',pollLag:'Poll + 1 token',read:'GameInput read',readLag:'GameInput read + 1 token',adjusted:'Read + partial release',guarded:'Player control ('+variants?.guarded?.eligible+' eligible)'}
 const trial=variants?Object.entries(variants).map(([k,v])=>`<tr><td>${names[k]}</td><td>${v.changed}</td><td>${deg(v.mean)}</td><td>${deg(v.p95)}</td><td>${deg(v.peak)} · #${v.peakFrame}</td></tr>`).join(''):''
 const score=(label,s)=>s?.count?`<tr><td>${label}</td><td>${s.count}</td><td>${s.moving}</td><td>${deg(s.hold)} / ${deg(s.error)}</td><td>${deg(s.hold95)} / ${deg(s.error95)}</td><td>${deg(s.peak)} · #${s.peakFrame}</td><td>${s.better} / ${s.worse}</td></tr>`:''
 return `<section class="panel"><h2>Camera prediction · Observation only</h2>
 <p class="info">Angular error in degrees, held view / 30 Hz forecast. Moving starts at 0.01°. Includes stops. Camera read and scoring median ${p.cpuNs==null?'—':show(p.cpuNs/1000,2)} µs before logging.</p>
 <div class="scroll"><table><thead><tr><th>Origin frame</th><th>Scored</th><th>Moving</th><th>Mean °</th><th>p95 °</th><th>Worst forecast °</th><th>Better / worse</th></tr></thead><tbody>${score('1501–6000',p)}${score('Stick · 5115–5505',p.turn)}</tbody></table></div>
 ${trial?`<p class="info">${p.turn?'Stick · '+esc(route)+' · 5115–5505':'1501–6000'} · Repeat the last rotation without clock scaling. The player control rule requires two consecutive observations of the same active input. Ineligible frames hold the view.</p>
 <div class="scroll"><table><thead><tr><th>Rule</th><th>Held or damped</th><th>Mean °</th><th>p95 °</th><th>Worst °</th></tr></thead><tbody>${trial}</tbody></table></div>`:''}
 ${(p.turn||p).contexts?`<p class="info">Camera context · ${Object.entries((p.turn||p).contexts).map(([k,v])=>esc(k)+' '+v).join(' · ')}</p>`:''}
 <p class="info">Skipped · ${Object.entries(p.skips).map(([k,v])=>esc(k)+' '+v).join(' · ')||'none'}</p></section>`
}
function bindPanel(r){
 const b=r.bindOwners,views=r.cacheResidency||[]
 if(!b&&!views.length)return ''
 const mib=v=>v==null?'—':show(v/1048576,2)
 const rows=[['GPU',b?.card],['System',b?.pc]].filter(([,v])=>v).map(([name,v])=>{
  const p=v.peak
  const cells=[name,'#'+p.frame,...[p.total,p.chunks,p.idle,p.oversize,p.descriptor,p.directory,p.indirect,p.budget,p.constants,p.copy,v.idleMedian].map(mib),v.exact+'/'+v.samples,p.missed]
  return '<tr>'+cells.map(c=>'<td>'+c+'</td>').join('')+'</tr>'
 }).join('')
 const u=b?.use,pool=r.indirectSets
 return `<section class="panel"><h2>Binding memory · ${r.delivery?'#1501–6000':'Whole trace'}</h2>
 ${rows?`<p class="info">MiB at each pool's sampled peak. Idle is a subset of chunks. Exact counts samples whose owners add up to the total. Independent counters can briefly disagree.</p>
 <div class="scroll"><table><thead><tr><th>Pool</th><th>Frame</th><th>Total</th><th>Chunks</th><th>Idle</th><th>Oversize</th><th>Descriptors</th><th>Address tables</th><th>Indirect</th><th>Budgets</th><th>Constants</th><th>Copies</th><th>Median idle</th><th>Exact</th><th>Missed tags</th></tr></thead><tbody>${rows}</tbody></table></div>`:''}
 ${u?`<p>Scratch chunks · #${u.first}–${u.last} · ${u.created} new. Used capacity across finished chunks · ${u.capacity?show(100*u.occupied/u.capacity,1)+'%':'—'}. Counts by bytes used · ≤64 KiB ${u.tiny} · ≤256 KiB ${u.small} · ≤1 MiB ${u.medium} · larger ${u.large}.</p>`:''}
 ${views.length?`<h3>NVIDIA cache · Whole trace</h3><p class="info">Sampled pages in the process working set. Mapping size includes nonresident pages.</p>
 <div class="scroll"><table><thead><tr><th>Look</th><th>View</th><th>Mapped MiB</th><th>Trim phase</th><th>Resident / sampled</th><th>Query µs</th></tr></thead><tbody>${views.map(v=>`<tr><td>${v.look}</td><td>${v.index}</td><td>${mib(v.bytes)}</td><td>${v.phase}</td><td>${v.valid}/${v.sampled}</td><td>${v.us}</td></tr>`).join('')}</tbody></table></div>`:''}
 ${pool?`<p>Indirect sets · last sample · ${pool.hits} reused, ${pool.misses} misses, ${pool.full} returns at capacity, ${pool.idle??'—'} idle.</p>`:''}
 </section>`
}
function heapPanel(h){
 if(!h)return ''
 const us=n=>n==null?'—':show(n/1000,2)+' µs'
 return `<section class="panel"><h2>GPU allocations · Whole trace</h2>
 <p>Card pressure · ${h.hot} target samples, ${h.over} above budget, ${h.busy} missed locks, ${h.eligible} with eligible spares.</p>
 <p>Largest eligible sample · ${show(h.peak/1048576,1)} MiB. Released by trial · ${show(h.released/1048576,1)} MiB across ${h.sweeps} sweeps. Growth attempts · ${h.growth}, worst ${show(h.growPeak,0)} µs.</p>
 <p>List constants · ${h.attached??'—'} MiB attached, ${h.idle??'—'} MiB on idle host lists, ${h.backs??'—'} MiB on cached back lists. Independent peaks.</p>
 <p>Slab replacements · ${h.rotations}. Lock held p95 · ${us(h.held95)}. Release p95 · ${us(h.release95)}. All placement waits ≥50 µs · ${h.slowWaits}.</p></section>`
}
function deliveryPanel(r){
 if(!r.frameCheck)return ''
 const d=r.delivery,peer=r.framePeer&&data.runs.find(x=>x.id===r.framePeer)
 const title=posePanel(r.pose,r.turnPattern)+'<section class="panel"><h2>Frame delivery · #1501–6000</h2>'
 if(!d)return title+'<p class="info">Missing, duplicate or incomplete samples. This run cannot be compared.</p></section>'
 const rows=(peer?[peer,r].sort((a,b)=>a.fgSetting-b.fgSetting):[r]).map(x=>{
  const m=x.delivery
  const cells=[x.fgSetting?'2×':'Off',x.id,show(m.fps,2),`${show(m.slowest,2)} · #${m.slowestAt}`,show(m.extra,2),show(m.streamline,2),show(m.dxgiRate,2),show(m.p99,2),show(m.peak,2),m.hitches,show(m.tickMs,2),show(m.fgMs,3),show(m.presentMs,3)]
  return '<tr>'+cells.map(v=>`<td>${v}</td>`).join('')+'</tr>'
 }).join('')
 const c=r.cadence,w=r.heapWindow
 const observed=c?.histogram.reduce((a,b)=>a+b,0)
 const gaps=c?.histogram.map((n,i)=>n?`${i}${i===17?'+':''} × ${n}`:'').filter(Boolean).join(' · ')
 const status=r.frameIssues?.length?'Excluded from pairing · '+r.frameIssues.join(', '):peer?'Matched settings, binary and completed warmup':'Waiting for a matching run'
 return `${title}<p class="info">${status}. Focused ${d.focused}/${d.frames} · Reflex ticks ${d.ticks} · DXGI samples ${d.dxgi}${r.fgSetting?` · Streamline samples ${d.covered} · 1× ${d.singles} · 2× ${d.doubles} · HUD-less inputs ${d.hudless} · Resets ${d.resets}`:''}</p>
 <div class="scroll"><table><thead><tr><th>FG</th><th>Run</th><th>Rendered</th><th>Slowest 60 · start</th><th>Extra</th><th>Streamline</th><th>DXGI</th><th>p99</th><th>Peak</th><th>≥45 ms</th><th>Tick to return</th><th>FG CPU</th><th>Present CPU</th></tr></thead><tbody>${rows}</tbody></table></div>
 <p class="info">Rates in FPS. Extra counts additional Streamline outputs when every query returned one or two. DXGI tracks Windows presentation counts. CPU times in ms. Tick to Present return excludes display latency.</p>
 ${w?`<p>VRAM across ${w.samples} sweeps · median ${show(w.median/1048576,1)} MiB · sampled peak ${show(w.peak/1048576,1)} MiB · minimum headroom ${show(w.margin/1048576,1)} MiB at #${w.closest}. Short spikes can fall between sweeps.</p>`:''}
 ${d.resetBlocks!=null?`<p class="info">Streamline minus DXGI · ${d.resetDelta} in ${d.resetBlocks} blocks containing a history reset · ${d.otherDelta} in the remaining blocks. Queued frames can cross a 60-frame boundary.</p>`:''}
 ${c?`<p class="info">DXGI resolved ${observed} of ${observed+c.missed} intervals · Discontinuities ${c.disjoint} · Last sampled frame ${c.last}. ${c.missed||c.disjoint?'Incomplete coverage. Gaps can hide uneven spacing. ':''}Refresh cycles × observations · ${gaps||'unavailable'}. Longest observed ${c.longest} cycles.</p>`:''}</section>`
}
function transitions(r){
 const rows=r.transitionWindows||[], trace=r.transitionTrace||[], counts=r.transferTotals, reads=r.mipReadTotals, scans=r.relayScans
 const video=r.videoMemory
 if(!rows.length&&!trace.length&&!r.gpuTrace?.length&&!counts&&!reads&&!scans&&!video)return ''
 const table=rows.map(w=>`<tr><td>${w.name}</td><td>${w.first}–${w.last}</td><td>${show(w.p99,2)}</td><td>${show(w.peak,2)} · #${w.at}</td><td>${w.following==null?'—':show(w.following,2)}</td><td>${w.pipelineWait??'—'}</td><td>${w.overBudget}</td><td>${w.late}</td><td>${w.streak}</td><td>${w.hitches}</td></tr>`).join('')
 const ms=u=>u==null?'—':show(u/1000,2)
 const mib=b=>b==null?'—':show(b/1048576,1)
 const graphics=rows.filter(w=>w.graphics).map(w=>{
  const g=w.graphics
  return `<tr><td>${w.name}</td><td>${show(g.active/1000,3)}</td><td>${g.over}</td><td>${show(g.sun/1000,3)}</td><td>${g.paired} / ${w.last-w.first+1}</td></tr>`
 }).join('')
 const passes=(r.gpuTrace||trace).filter(w=>w.queues?.[0]?.peak_us!=null).slice(0,20).map(w=>{
  const q=w.queues[0]
  return `<tr><td>#${w.frame}</td><td>${ms(w.interval_us)}</td><td>${mib(w.budgetBytes)}</td><td>${mib(w.targetBytes)}</td><td>${ms(q.active_us)}</td><td>${q.sun_marks?ms(q.sun_us):'—'}</td><td>${ms(q.peak_us)}</td><td>${esc(q.peak_name||'—')}</td></tr>`
 }).join('')
 const detail=trace.slice(0,20).map(w=>`<tr><td>#${w.frame}</td>${['interval','pipeline_peak','worker_peak','capacity_peak','relay','fence','sync','execute','residency','copy','readback','trim','compact','resolve','pacing','oversleep','present'].map(k=>`<td>${ms(w[k+'_us'])}</td>`).join('')}<td>${w.inflight??'—'}</td>${['0','1'].map(k=>`<td>${ms(w.queues?.[k]?.delay_us)} / ${ms(w.queues?.[k]?.active_us)}</td>`).join('')}</tr>`).join('')
 return `<section class="panel"><h2>Transitions · Frame intervals</h2>
 ${graphics?`<p class="info">Complete graphics windows by dispatch frame. Means include frames without sun work. Private Frame Generation work is excluded.</p>
 <div class="scroll"><table><thead><tr><th>Window</th><th>Mean active · ms</th><th>Active &gt;33.333 ms</th><th>Mean sun · ms</th><th>Frames with two sun marks</th></tr></thead><tbody>${graphics}</tbody></table></div>`:''}
 ${video?`<p class="info">VRAM · ${video.samples} sampled frames · minimum budget headroom ${mib(video.margin)} MiB at #${video.closest} · ${video.overTarget} over target · ${video.overBudget} over budget</p>`:''}
 ${passes?`<details><summary>Graphics work and VRAM headroom</summary><p class="info">Headroom at frame start, graphics times by dispatch frame. Sun combines the two tiled cascades. Peak identifies the longest single timestamp interval and can include multiple operations. GPU and CPU work can overlap.</p>
 <div class="scroll"><table><thead><tr><th>Frame</th><th>Interval · ms</th><th>Budget · MiB</th><th>Target · MiB</th><th>Active · ms</th><th>Sun · ms</th><th>Peak · ms</th><th>GPU mark</th></tr></thead><tbody>${passes}</tbody></table></div></details>`:''}
 ${scans?`<p class="info">Relay · ${scans.scans} scans · ${scans.blocked} blocked at the front · ${scans.taken} items retired · ${show(scans.total_ns/scans.scans,0)} ns per scan. Complete blocks only. Includes fence queries and unlock. Excludes GPU waits and retirement work.</p>`:''}
 ${reads?`<p class="info">Mip read pool misses ≥128 KiB · ${reads.misses} blocks · ${show(reads.bytes/1048576,1)} MiB requested · ${ms(reads.alloc_us)} ms allocating · ${reads.fallbacks} fallbacks. Totals cover reported batches and exclude later writes.</p>`:''}
 ${counts?`<p class="info">Reported batches · ${counts.early} early requests · ${counts.merged} merged uploads · ${counts.duplicates} repeated copies skipped · ${counts.deferred} deferred maintenance passes · ${counts.limited??'—'} compaction passes shortened · ${show(counts.retired/1048576,2)} MiB retired early</p>`:''}
 ${table?`<p class="info">Next shows the interval immediately following the peak. Pipeline shows the longest logged draw or dispatch wait anywhere in that window. Compare windows with similar cache history. The budget column assumes a 30 FPS target. A streak counts consecutive intervals of at least 40 ms. The camera window uses frame offsets corresponding to 117–128 seconds at 30 FPS. Check the scene against the capture or stage trace.</p>
 <div class="scroll"><table><thead><tr><th>Window</th><th>Frames</th><th>p99 · ms</th><th>Peak · ms</th><th>Next · ms</th><th>Pipeline · ms</th><th>&gt;33.333 ms</th><th>≥40 ms</th><th>Streak</th><th>≥45 ms</th></tr></thead><tbody>${table}</tbody></table></div>`:''}
 ${detail?`<details><summary>Longest traced intervals · ms</summary><p class="info">Peaks show the longest logged pipeline wait, submission worker wait and relay capacity wait finishing within the approximate interval. Waits can start earlier and overlap. Worker peaks require a deferred list trace. Blank cells mean no matching report. Sync includes the synchronous fence and driver call. Relay waits for submission work to retire. Device columns show maximum queue delay and measured active spans by dispatch frame. Missing or short GPU batches are blank. Use a separate GPU timing run.</p>
 <div class="scroll"><table><thead><tr><th>Frame</th><th>Interval</th><th>Pipeline peak</th><th>Worker peak</th><th>Capacity peak</th><th>Relay</th><th>Fence</th><th>Sync</th><th>Execute</th><th>Residency</th><th>Copy</th><th>Readback wait</th><th>Trim</th><th>Compact</th><th>Resolve</th><th>Pacing</th><th>Oversleep</th><th>Present</th><th>In flight</th><th>Graphics · delay / active</th><th>Compute · delay / active</th></tr></thead><tbody>${detail}</tbody></table></div></details>`:''}</section>`
}
function restartReview(r){
 const markers=r.restartFrames
 if(!markers)return ''
 const frame=n=>r.captures?.includes(n)?`<a class="link" href="../captures/${r.id}/frame-${n}.png" target="_blank" rel="noopener">#${n} ↗</a>`:`#${n}`
 let rows=''
 for(let i=0;i<markers.length;i+=2){
  const [start,after,end=Infinity]=markers.slice(i,i+3)
  const index=r.stalls.findIndex(([n])=>n>=start&&n<end)
  const slow=index<0?'—':`<button class="link" data-example="${r.id}" data-index="${index}">#${r.stalls[index][0]} · ${show(r.stalls[index][1])} ms ↗</button>`
  rows+=`<tr><td>${1+Math.floor(i/6)}</td><td>${['Checkpoint 1','Checkpoint 2','Mission'][i%6/2]}</td><td>${frame(start)}</td><td>${frame(after)}</td><td>${slow}</td></tr>`
 }
 return `<section class="panel" id="restart-review"><h2>Restart review · Full session</h2>
 <p class="info">Planned menu actions. Open linked captures to verify the selection and result. Plain numbers have no capture. The longest logged frame ≥66 ms runs from each menu marker up to the next menu or session end. This includes gameplay and cutscenes.</p>
 <div class="scroll"><table><thead><tr><th>Cycle</th><th>Action</th><th>Menu</th><th>After</th><th>Slow frame</th></tr></thead><tbody>${rows}</tbody></table></div></section>`
}
function overview(){
 const sample=interval(run),x=stats(sample)
 return `<div class="between space"><div class="title"><span>Test run</span>${select('session',run)}<span class="tag">${run.size?'DLSS '+run.size:'No 3D sample'}</span><span class="tag">${run.fg?'DLSS-G measured':run.fgSetting===0?'FG off':'No FG sample'}</span></div>
 ${run.windows.at(-1)[1]>=2450?rangeSwitch():''}
 <a href="#compare" id="compare-current" class="link">Compare runs &nbsp;↗</a></div>
 ${cards(sample)}
 <div class="cols"><article class="panel"><div class="between"><h2>Frame time <small> &nbsp; ms</small></h2>
 <div class="switch">${[[5,'Max'],[4,'p99'],[3,'p95']].map(([i,v])=>`<button data-mode="${i}" class="${i===mode?'active':''}">${v}</button>`).join('')}</div></div>
 <div class="legend"><span><i class="dot" style="--color:var(--orange)"></i>${['','','','95th percentile','99th percentile','Window maximum'][mode]}</span><span><i class="dot" style="--color:var(--mint)"></i>Median</span><span>┄ &nbsp;33.3 ms budget</span></div>
 <div class="plot" tabindex="0" aria-label="Explore the time windows with arrow keys"></div>
 <div class="between small muted"><span>${x.frames.toLocaleString('en-US')} frames${sample.boundary?' after #'+sample.boundary[1]:' reported'}</span><span>Time since first report · min:sec</span></div></article>${stalls(sample)}</div>
 ${run.portwatch?`<section class="panel"><h2>Portwatch · Local test</h2><p class="info">${graphicsLabel(run)} · ${run.localMatch?'DLSS Quality and 4K surface confirmed':'Requested profile unverified or mismatched'}. Display mode, driver overrides and external frame generation require separate verification.</p></section>`:''}
 ${restartReview(run)}
 ${deliveryPanel(run)}
  ${heapPanel(run.heaps)}
  ${bindPanel(run)}
 ${transitions(run)}
 ${hitchPanel(run)}
 ${stagePanel(run)}
 ${memoryPanel(run)}
 <section class="panel"><div class="between"><h2>Recent runs</h2><a class="link" href="#runs">View all ${data.runs.length} &nbsp;→</a></div>${table(data.runs.slice(0,4))}</section>
 <details><summary>Session details &amp; measurement notes · ${run.errors} errors · ${run.end}</summary>
 <p class="info">Base revision ${run.revision||'unknown'} · Startup warm-up ${show(run.warm===null?null:run.warm/1000,2)} s · Peak private memory ${show(run.ram?run.ram/1024:null,2)} GiB · Process writes ${run.writes??'—'} MiB · Pipeline wait messages ${run.waits} · Warnings ${run.warnings}</p>
 ${run.binary?`<p class="info">Binary ${run.binary} · Command-list workers ${run.listThreads||'automatic'} · Buffer search shortcut ${run.pieceSkip?'on':'off'} · Startup binds ${run.binds?run.binds.bound+' in '+show(run.binds.elapsed_us/1000,1)+' ms':run.primeBinds?'requested, no batch recorded':'off'}${run.maxBind?' · Longest sampled bind '+show(run.maxBind,2)+' ms':''}</p>`:''}
 ${run.depthPaging?`<p class="info">Depth paging requested · ${({off:'synchronous',twins:'companion textures',both:'depth and companion textures'})[run.depthPaging]}${run.driverCalls?' · Longest sampled calls · '+Object.entries(run.driverCalls).map(([k,v])=>k+' '+show(v,2)+' ms').join(' · '):''}</p>`:''}
 ${run.streamline?`<p class="info">Streamline messages · Backbuffer extent ${run.streamline.extent||0} · Alignment ${run.streamline.alignment||0} · Present synchronization ${run.streamline.sync||0} · Timer resets ${run.streamline.reset||0} · VRAM warnings ${run.streamline.vram||0}</p>`:''}
 ${run.fgIntervals?`<p class="info">Complete DLSS-G intervals · 1× ${run.fgIntervals.single} · 2× ${run.fgIntervals.doubled} · Other ratios ${run.fgIntervals.partial} · Restarts after focus returned ${run.focusRearms||0}</p>`:''}
 ${run.firstPress?`<p class="info">First scripted press · Frame ${run.firstPress.frame} · ${show(run.firstPress.seconds,3)} s after process start</p>`:''}
 ${run.entryFrame?`<p class="info">First DLSS frame · ${show(run.entryFrame,2)} ms${run.launchToWorld!=null?' · Launch log to first world present '+show(run.launchToWorld,3)+' s':''}${run.afterEntry?' · Next '+run.afterEntry.frames+' frames peaked at '+show(run.afterEntry.peak,2)+' ms · '+run.afterEntry.over45+' at or above 45 ms':''}</p>`:''}
 ${run.reserves?`<p class="info">Prepared at startup · ${Object.entries(run.reserves).map(([k,n])=>n+' '+({scratch:'scratch chunks',allocators:'direct allocators',owned:'owned buffers',uploaded:'upload buffers'})[k]).join(' · ')}</p>`:''}
 ${run.entryTextures?`<p class="info">Entry textures · ${run.entryTextures.prepared} of ${run.entryTextures.candidates} candidates prepared in ${run.entryTextures.batches} batches</p>`:''}
 ${run.entryTargets?.ranges!=null?`<p class="info">Entry targets · ${run.entryTargets.ready??'—'} heaps · ${run.entryTargets.ranges} ranges · ${show(run.entryTargets.kib/1024,1)} MiB assigned</p>`:''}
 ${run.stabilitySeconds?`<p class="info">Isolated stability test · Planned ${run.stabilitySeconds} seconds · Excluded from benchmarks</p>`:''}
 ${run.suspend?`<p class="info">${run.suspend.constraints!=null?'Constrain callbacks completed · '+run.suspend.constrained+' / '+run.suspend.constraints+' · ':''}Suspend callbacks completed · ${run.suspend.completed} / ${run.suspend.routines} · Elapsed ${run.suspend.elapsedMs??'—'} ms · Deadline ${run.suspend.limitMs} ms</p>`:''}
 ${run.suspend?.store?`<p class="info">Save store at exit · ${run.suspend.store} · Waited ${run.suspend.storeMs} ms</p>`:''}
 ${run.priority?`<p class="info">Slow pipelines ready before launch · ${run.priority.ready} / ${run.priority.important} matched${run.priority.priority_ms?' · Priority batch finished at '+show(run.priority.priority_ms/1000,2)+' s':''} · Related variants ready · ${run.priority.predicted_ready} / ${run.priority.predicted} queued${run.priority.limited?' · Reduced queue under load':''}</p>`:''}
 <p class="info">Full runs include loading. The 3D range uses complete windows 55–201 seconds after the first DLSS initialization. The timing marker cannot distinguish cutscenes from gameplay. Worst p99 is the highest five-second window percentile. Peak GPU is sampled dedicated memory. Process writes include buffered I/O and do not measure SSD wear.</p>
 <p>${run.fg?'Streamline counted '+run.fg[2]+' presentations for '+run.fg[1]+' inputs over '+run.fg[3]+' seconds.':'No complete Streamline intervals available.'} Only fully sampled output intervals count. Presentation counts cannot verify monitor scanout. Up to 100 slow frames are available per run. A suspend timeout means the deadline expired before all callbacks finished.</p></details>`
}
function runs(){
 return `<div class="panel"><div class="between"><h2>Session history</h2><div class="row"><input aria-label="Filter runs" id="search" type="search" value="${esc(filter)}" placeholder="Time, resolution or DLSS-G"><select id="sort" aria-label="Sort runs"><option value="new">Latest first</option><option value="peak">Longest frame</option><option value="time">Longest run</option></select></div></div><div id="results"></div></div>`
}
function results(){
 const rows=data.runs.filter(r=>(pretty(r.id)+' '+r.id+' '+(r.revision||'')+' '+r.size+' '+(r.fg?'DLSS-G':'')).toLowerCase().includes(filter.toLowerCase()))
 if(sort!=='new'){const k=sort==='peak'?'max':'seconds';rows.sort((a,b)=>stats(b)[k]-stats(a)[k])}
 $('#results').innerHTML=rows.length?table(rows.slice(0,listLimit))+(rows.length>listLimit?'<button id="more" class="break">Show more</button>':''):'<p class="info">No runs match that filter.</p>'
}
function imagePair(title,caption,left,right,controls=''){
 return `<section class="panel break"><h2>${title} · 1080p</h2><p class="info">${caption}</p>${controls}
 <div class="compare"><img src="../${left[0]}" alt="${left[1]}"><div class="overlay"><img src="../${right[0]}" alt="${right[1]}"></div><span class="split"></span></div>
 <input class="slider" type="range" aria-label="Compare ${title} captures"><div class="between"><span>${left[1]}</span><span>${right[1]}</span></div></section>`
}
const views=[{},{}]
function visualTimings(captureBuild){
 const samples=data.runs.filter(r=>r.binary&&r.replay&&!r.diagnostics&&!r.portwatch&&
  r.rt==='Hardware'&&r.output==='1920x1080'&&r.fgSetting===0&&!r.fg&&r.water?.enabled&&
  r.keptMipsMiB===64&&r.arenaMiB===64&&[128,512].includes(r.inflateMiB)&&!r.streamOverride&&!r.mipBias&&!r.negateJitter&&['K','M'].includes(r.preset))
 if(!samples.length)return ''
 const latest=samples[0].binary
 return [...new Set([latest,captureBuild])].map(build=>timingTable(samples.filter(r=>r.binary===build),build,build===latest)).join('')
}
function timingTable(samples,build,latest){
 if(!samples.length)return ''
 let skipped=false
 const rows=samples.slice(0,12).map(r=>{
  const x=stats(replayRange(r))
  if(x.skipped)skipped=true
  const h=r.hitchMs===45?r.replayHitches:null
  const variant=[r.size,r.dlaa?'DLAA':'',r.preset,r.submitAhead?'Ahead':'',r.storageWorkers?r.storageWorkers+' workers':'',r.listThreads?r.listThreads+' list threads':'',
   listPolicy(r),
   r.inflateMiB!==512?r.inflateMiB+' MiB zlib':'',r.zlibRecycle?'Recycle':'',r.rampCache==='1'?'Ramp cache':'',
   r.textureBlock&&r.textureBlock!==128?r.textureBlock+' MiB blocks':''].filter(Boolean).join(' · ')
  return `<tr><td><button class="link" data-run="${r.id}">${time(r.id)}</button></td><td>${variant}</td><td>${r.reflex||'—'}</td><td>${r.dof?'On':'Off'}</td><td>${r.sharpen?.join(' ')||'—'}</td><td>${r.gpu??'—'}</td><td>${show(x.fps,2)}${x.skipped?'*':''}</td><td>${show(x.p99)}</td><td>${show(x.max)}</td><td>${h?.count??'—'}</td><td>${h?.transition??'—'}</td><td>${show(h?.overBudgetMs)}</td></tr>`
 })
 return `<section class="panel break"><h2>${latest?'Frame times without capture':'Capture build · frame times without capture'}</h2>
 <p class="info">Main profile · Hardware RT · Frame generation off · Build ${build}. Timings use complete reports in the 55–201 second 3D range. GPU peak covers the whole session.</p>
 ${skipped?'<p class="info">* FPS excludes inconsistent timestamps. Frame times and hitch counts include all reports in the range.</p>':''}
 <div class="scroll"><table><thead><tr><th>Session</th><th>Input · preset</th><th>Reflex</th><th>DOF</th><th>Sharpener</th><th>GPU peak · MiB</th><th>FPS</th><th>Worst p99 · ms</th><th>Max · ms</th><th>≥45 ms</th><th>117–128 s</th><th>Excess · ms</th></tr></thead><tbody>${rows.join('')}</tbody></table></div>
 <p class="info">The 117–128 s column counts slow intervals during the opening camera transition, timed from the first DLSS frame. Excess adds the time beyond 33.3 ms for all logged intervals of 45 ms or more in the measured range.</p></section>`
}
function fidelity(){
 const captures=data.runs.filter(r=>r.captures?.length&&r.output==='1920x1080'&&!r.portwatch)
 if(!captures.length)return '<section class="panel"><h2>Full-resolution captures</h2><p class="info">Launch Chaser Play with -TestProfile -TestVariant 063 -FidelityCheck to record a set of 1080p frames.</p></section>'
 const manual=captures.find(r=>r.screenshots)
 const main=captures.filter(r=>!r.screenshots&&r.size==='1280x720'&&r.water?.enabled&&r.rt==='Hardware'&&!r.mipBias&&!r.negateJitter&&r.preset==='K')
 const standard=r=>r.captures.includes(5340)&&r.captures.includes(4640)
 const clear=main.find(r=>!r.dof&&standard(r))
 const cinematic=main.find(r=>r.dof&&standard(r))
 const candidate=clear||captures[0]
 const reference=cinematic&&cinematic!==candidate?cinematic:captures.find(r=>r!==candidate)||candidate
 const shot=(id,n)=>captures.find(r=>r.id===id&&r.captures.includes(n))
 const wires=['DLSS K vs M',shot('20261212-215242-873',4140),shot('20261212-215703-529',4220),4140,4220]
 if(!views[0].id&&wires[1]&&wires[2]&&wires[1].binary===wires[2].binary){
  views.forEach((v,i)=>{v.id=wires[1+i].id;v.frame=wires[3+i]})
 }
 const selected=views.map((view,i)=>{
  const r=captures.find(c=>c.id===view.id)||(i?candidate:reference)
  const frame=r.captures.includes(view.frame)?view.frame:r.captures.includes(5340)?5340:r.captures[0]
  view.id=r.id
  view.frame=frame
  return {r,frame,src:`captures/${r.id}/frame-${frame}.png`}
 })
 const controls=selected.map(({r,frame,src},i)=>{
  const side=i?'Right':'Left'
  const options=captures.map(c=>`<option value="${c.id}" ${c===r?'selected':''}>${time(c.id)} · ${c.screenshots?'F12 · ':''}${graphicsLabel(c)}</option>`).join('')
  const frames=r.captures.map(n=>`<option value="${n}" ${n===frame?'selected':''}>#${n}</option>`).join('')
  return `<div class="title"><select aria-label="${side} capture" data-side="${i}" data-pick="id">${options}</select>
   <select aria-label="${side} frame" data-side="${i}" data-pick="frame">${frames}</select>
   <a class="link" href="../${src}" target="_blank" rel="noopener">Full size ↗</a>
   <small>DOF ${r.dof?'on':'off'} · ${r.water?r.water.targets+' isolated targets · '+r.water.pool+' MiB pool':'Water data unavailable'}${r.binary?' · '+r.binary:''}</small></div>`
 }).join('')
 const images=selected.map(({r,frame,src})=>[src,`${time(r.id)} · #${frame}`])
 const choices=[['Depth of field',cinematic,clear,5340,5340],
  ['DLSS input',clear,captures.find(r=>r.size==='1472x832'&&!r.dof&&r.water?.enabled&&r.rt==='Hardware'&&!r.mipBias&&!r.negateJitter&&r.preset==='K'&&standard(r)),5340,5340],
  ['Water isolation',captures.find(r=>r.size==='1280x720'&&r.dof&&r.water?.enabled===false),cinematic,4640,4640]]
 // The opening camera reaches similar positions at different frame numbers.
 choices.push(['Texture bias',shot('20261212-212718-027',4096),shot('20261212-213118-856',4140),4096,4140])
 choices.push(['Power lines',shot('20261212-212718-027',4100),shot('20261212-213519-959',4142),4100,4142])
 choices.push(wires)
 choices.push(['Boat K vs M',shot('20261212-215242-873',4654),shot('20261212-215703-529',4756),4654,4756])
 const quality=shot('20261213-014112-183',4050),ultra=shot('20261213-014520-517',4050)
 choices.push(['Bridge Quality vs Ultra',quality,ultra,4050,4050])
 choices.push(['Boat Quality vs Ultra',quality,ultra,4680,4680])
 choices.push(['Cables in motion',quality,quality,4140,4145])
 const native=shot('20261213-014928-898',3873)
 const isolated=shot('20261213-015805-092',3821)
 const waterFix='DLAA water fix · across builds'
 if(native?.dlaa){
  choices.push(['Bridge Ultra vs DLAA · before fix',ultra,native,4050,3873])
  choices.push(['Boat Quality vs DLAA · before fix',quality,native,4680,4428])
  if(isolated?.dlaa&&native.water?.targets===0&&isolated.water?.targets>0&&native.preset===isolated.preset&&native.dof===isolated.dof){
   choices.unshift([waterFix,native,isolated,3873,3821])
  }
 }
 if(manual)choices.push(['Latest F12',manual,manual,manual.captures.at(-2)??manual.captures.at(-1),manual.captures.at(-1)])
 const trace=data.runs.find(r=>r.frameStages?.some(s=>s.at>=55&&s.at<=201)&&!r.portwatch)
 const buttons=choices.filter(([name,a,b,x,y])=>a&&b&&a.captures.includes(x)&&b.captures.includes(y)&&(a.binary===b.binary||name===waterFix)&&a.rt===b.rt&&a.sharpen?.join()===b.sharpen?.join())
  .map(([name,a,b,x,y])=>`<button data-pair="${a.id},${b.id}" data-frames="${x},${y}">${name}</button>`).join('')
 return imagePair('Phase 4 · Visual fidelity','Click an area for 3× magnification. Click again to reset. Drag the slider to compare the original captures. Frame numbers can drift between launches.',
  images[0],images[1],`<div class="tablinks">${buttons}${trace?`<button data-run="${trace.id}">Latest stage trace ↗</button>`:''}</div><div class="two space">${controls}</div>`)+visualTimings(selected[1].r.binary)
}
function compare(){
 const long=[first,second].every(r=>r.windows.at(-1)[1]>=2450)
 const replay=!!(first.replay&&second.replay)
 const [ref,candidate]=[first,second].map(r=>long&&(trim!==2||replay)?interval(r):r)
 const a=stats(ref),b=stats(candidate)
 const values=[['Rendered FPS',a.fps,b.fps],['Worst p99 · ms',a.p99,b.p99],['Longest frame · ms',a.max,b.max],['Windows over 50 ms',a.late,b.late],['Report span · s',a.seconds,b.seconds],['Presented FPS · full run',first.fg?.[0],second.fg?.[0]],['GPU peak · full run · MiB',first.gpu,second.gpu],['Startup warm-up · ms',first.warm,second.warm],['3D entry frame · ms',first.entryFrame,second.entryFrame],['Last reported worker wait at entry · ms',first.entryWorker,second.entryWorker],['Startup binds · ms',first.binds?.elapsed_us/1000,second.binds?.elapsed_us/1000],['Longest sampled bind · ms',first.maxBind,second.maxBind],...['Command list reset','Depth companion','Texture creation'].filter(k=>first.driverCalls?.[k]!=null||second.driverCalls?.[k]!=null).map(k=>[k+' peak · ms',first.driverCalls?.[k],second.driverCalls?.[k]])]
 values.push(...[
  ['First scripted press · s',first.firstPress?.seconds,second.firstPress?.seconds],
  ['Launch log to first world present · s',first.launchToWorld,second.launchToWorld],
  ['Next 120 frames · peak ms',first.afterEntry?.peak,second.afterEntry?.peak],
  ['Next 120 frames · at least 45 ms',first.afterEntry?.over45,second.afterEntry?.over45]
 ].filter(([,x,y])=>x!=null||y!=null))
 values.push(['Texture heap base block · MiB',first.textureBlock,second.textureBlock],
  ['Streaming target · MiB',first.streamTarget,second.streamTarget],
  ['Min sampled GPU budget margin · MiB',first.minGpuMargin,second.minGpuMargin],
  ['Decoded zlib limit · MiB',first.inflateMiB,second.inflateMiB],
  ['Retained arena limit · MiB',first.arenaMiB,second.arenaMiB],
  ['Decoded zlib reuse · MiB',first.inflateTotals?.[2],second.inflateTotals?.[2]],
  ['Recycled zlib buffers',first.buffersReused?.[0],second.buffersReused?.[0]],
  ['Cache write allowance · MiB',first.cacheLimits?.[0]/1048576,second.cacheLimits?.[0]/1048576],
  ['Cache queue · MiB',first.cacheLimits?.[1]/1048576,second.cacheLimits?.[1]/1048576],
  ['Inactive texture override · MiB',first.keptMipsMiB,second.keptMipsMiB],
  ['Peak sampled inactive textures · MiB',first.compaction?.kept_mb,second.compaction?.kept_mb],
  ['Texture compaction · MiB moved',first.compaction?.moved_mb,second.compaction?.moved_mb],
  ['Texture moves without room',first.compaction?.no_room,second.compaction?.no_room],
  ['Peak resident · sampled MiB',first.workingPeak,second.workingPeak],
  ['Peak private · full run · MiB',first.ram,second.ram],['Min available RAM · MiB',first.ramFree,second.ramFree],
  ['Min free commit · MiB',first.commitFree,second.commitFree],['Process writes · MiB',first.ioBytes/1048576,second.ioBytes/1048576],
  ['Decoded cache growth · MiB',cacheGrowth(first),cacheGrowth(second)],['Pages out · system',first.storage?.pagesOut,second.storage?.pagesOut])
 if(first.replayHitches&&second.replayHitches&&first.hitchMs===second.hitchMs)
  values.push(['3D intervals ≥ '+first.hitchMs+' ms',first.replayHitches.count,second.replayHitches.count])
 return `<section class="panel"><div class="two">${[['Reference',first],['Candidate',second]].map(([k,r])=>`<div class="title">${k}${select(k,r)}</div>`).join('')}</div>
 ${first===second?'<p class="info">Select a second run for comparison. Automatic selection requires a matching graphics profile.</p>':!comparable(first,second)?'<p class="info">Graphics profiles differ or a 4K run is incomplete. Check the settings and timing range before comparing.</p>':''}
 <div class="between break">${long?rangeSwitch(replay):''}${ref.boundary?`<small>Reference after #${ref.boundary[1]} · Candidate after #${candidate.boundary[1]}</small>`:''}</div>
 <div class="scroll"><table><thead><tr><th>Measure</th><th>Reference</th><th>Candidate</th><th>Change</th></tr></thead><tbody>${values.map(([k,a,b])=>`<tr><td>${k}</td><td>${show(a,2)}</td><td>${show(b,2)}</td><td>${Number.isFinite(a)&&Number.isFinite(b)?(b>a?'+':'')+show(b-a,2):'—'}</td></tr>`).join('')}</tbody></table></div>
 <p class="info">The entry frame includes the first DLSS initialization. Bind timing records at most 128 calls taking at least 2 ms. A dash means no sample. Match scenes, runtime and cache state before attributing changes to a setting. Frame generation counts only successful measurement intervals.</p></section>
 ${data.rtShots?imagePair('Ray tracing','DLSS Quality · FG off. Drag to compare separate captures of the same shot. Motion and exposure can vary.',
  ['captures/compare-rt/on.png','RT on'],['captures/compare-rt/off.png','RT off']):''}
 ${data.shots?imagePair('Image quality','Frame Gen off in both captures. The camera, traffic and lighting vary slightly. Drag to compare.',
  ['runs/compare-quality/frame-6600.png','Quality · 1280×720'],['runs/compare-sharp/frame-6600.png','Ultra Quality · 1472×832 · DOF off']):''}`
}
function memoryChecks(){
 const runs=data.runs.filter(r=>r.replay&&!r.diagnostics&&!r.portwatch&&r.ioFinal&&r.binary&&r.storage?.seconds)
 if(!runs.length)return ''
 const latest=runs[0]
 const rows=runs.filter(r=>r.binary===latest.binary&&comparable(r,latest)).slice(0,6).map(r=>{
  const x=stats(replayRange(r))
  return `<tr><td><button class="link" data-run="${r.id}">${pretty(r.id)}</button></td><td>${r.inflateMiB??'—'} / ${r.arenaMiB??'—'}</td><td>${r.ram??'—'}</td><td>${r.minGpuMargin??'—'}</td><td>${show(r.ioBytes/1048576,2)}</td><td>${show(cacheGrowth(r),3)}</td><td>${r.storage.pagesOut??'—'}</td><td>${show(x.fps,2)}</td><td>${show(x.p99)}</td><td>${show(x.max)}</td></tr>`
 })
 return `<section class="panel"><h2>Phase 3 · Memory checks</h2>
 <p class="info">${graphicsLabel(latest)} · ${latest.binary}. Only sessions with a complete 3D range and an exit I/O counter are included. Memory and writes cover the full run. All sizes are in MiB.</p>
 <div class="scroll"><table><thead><tr><th>Session</th><th>Zlib / arena</th><th>Private peak</th><th>Min GPU margin</th><th>Process writes</th><th>Cache growth</th><th>System pages out</th><th>FPS</th><th>Worst p99 · ms</th><th>Max · ms</th></tr></thead><tbody>${rows.join('')}</tbody></table></div>
 <p class="info">Process writes include buffered I/O. Open a session for whole-drive counters and RAM headroom. Short replays cannot establish long-session stability.</p></section>`
}
function portwatchChecks(){
 const runs=data.runs.filter(r=>r.portwatch&&!r.diagnostics).slice(0,10)
 if(!runs.length)return ''
 const rows=runs.map(r=>{
  const x=r.localMatch&&r.replay?stats(replayRange(r)):null
  const status=!r.localMatch?'Check settings':!x?'Incomplete':'Measured'
  return `<tr><td><button class="link" data-run="${r.id}">${pretty(r.id)}</button></td><td>${r.rt==='Hardware'?'On':r.rt==='Off'?'Off':'—'}</td><td>${streamingTarget(r)}</td><td>${r.textureBlock??'—'}</td><td>${status}</td><td>${show(x?.fps,2)}</td><td>${show(x?.p99)}</td><td>${show(x?.max)}</td><td>${r.gpu??'—'}</td><td>${r.minGpuMargin??'—'}</td><td>${r.ramFree??'—'}</td></tr>`
 })
 return `<section class="panel"><h2>Portwatch · 4K local tests</h2>
 <p class="info">DLSS Quality · 2560×1440 → 3840×2160 · FG off. Timings require matching renderer settings and complete reports in the 55–201 second 3D range. Compare RT modes at the same streaming target and block size.</p>
 <div class="scroll"><table><thead><tr><th>Session</th><th>RT</th><th>Stream · MiB</th><th>Block · MiB</th><th>3D range</th><th>FPS</th><th>Worst p99 · ms</th><th>Max · ms</th><th>GPU peak · MiB</th><th>Min GPU margin · MiB</th><th>Min free RAM · MiB</th></tr></thead><tbody>${rows.join('')}</tbody></table></div>
 <p class="info">Memory samples cover the whole run. Negative GPU margin means usage exceeded the Windows budget at a sampled point. Display mode and driver settings still need separate verification.</p></section>`
}
function streamingChecks(){
 const runs=data.runs.filter(r=>r.replay&&r.storage?.seconds&&r.textureBlock&&r.binary&&!r.diagnostics)
 const latest=runs.find(r=>!r.portwatch)||runs[0]
 if(!latest)return ''
 const rows=runs.filter(r=>r.binary===latest.binary&&comparable(r,latest,{varyBlock:true})).slice(0,6).map(r=>{
  const x=stats(replayRange(r))
  return `<tr><td><button class="link" data-run="${r.id}">${pretty(r.id)}</button></td><td>${streamingTarget(r)}</td><td>${r.textureBlock}</td><td>${r.keptMipsMiB??'—'}</td><td>${r.compaction?.moved_mb??'—'}</td><td>${r.priority?r.priority.ready+' / '+r.priority.important:'—'}</td><td>${r.gpu??'—'}</td><td>${show(x.fps,2)}</td><td>${show(x.p99)}</td><td>${show(x.max)}</td><td>${r.waits}</td></tr>`
 })
 return `<section class="panel"><h2>Texture streaming and pipeline waits</h2>
 <p class="info">Binary ${latest.binary} · ${latest.size} input · Frame Generation ${latest.fg?'on':'off'}. FPS and frame times cover complete reports in the 55–201 second 3D range. Peak dedicated GPU memory and pipeline wait messages cover the full session.</p>
 <div class="scroll"><table><thead><tr><th>Session</th><th>Stream · MiB</th><th>Block · MiB</th><th>Inactive override · MiB</th><th>Moved · MiB</th><th>Priority ready</th><th>GPU · MiB</th><th>FPS</th><th>Worst p99 · ms</th><th>Max · ms</th><th>Wait messages</th></tr></thead><tbody>${rows.join('')}</tbody></table></div>
 <p class="info">A single hitch can produce several wait messages. Check for new pipelines and scene changes before attributing a difference to texture block size.</p></section>`
}
function phaseTwoChecks(){
 const runs=['182219-232','182612-303'].map(id=>data.runs.find(r=>r.id==='20261212-'+id))
 if(!runs.every(r=>r?.replay&&r.depthPaging==='both'&&r.binary===runs[0].binary&&!r.diagnostics))return ''
 const rows=runs.map(r=>{
  const {start,end}=r.replay
  const x=stats({...r,windows:r.windows.slice(start+1,end+1),boundary:r.windows[start]})
  return `<tr><td><button class="link" data-run="${r.id}">${time(r.id)}</button></td><td>${show(r.entryFrame)} ms</td><td>${show(r.entryWorker)} ms</td><td>${show(x.fps,2)}</td><td>${show(x.p99)} ms</td><td>${show(x.max)} ms</td><td>${r.waits}</td></tr>`
 })
 return `<section class="panel"><h2>Phase 2 · Validation</h2>
 <p class="info">Binary ${runs[0].binary} · 30 FPS cap · DLSS Quality · Frame Generation off. FPS, worst window p99 and longest frame cover complete reports 55–201 seconds after the first DLSS initialization. Pipeline waits cover the full run.</p>
 <div class="scroll"><table><thead><tr><th>Local run</th><th>3D entry</th><th>Last entry wait</th><th>FPS</th><th>Worst p99</th><th>Longest</th><th>Pipeline waits</th></tr></thead><tbody>${rows.join('')}</tbody></table></div>
 <p class="info">The opening sequence still includes loading stalls. Both runs hit the one-second suspend deadline on exit. New-area travel and manual checkpoint reloads need separate validation.</p></section>`
}
function depthComparison(){
 const ids=['180937-239','181021-141','181105-020','181150-670','181234-577','181318-572']
 const runs=ids.map(id=>data.runs.find(r=>r.id==='20261212-'+id))
 if(!runs.every(r=>r?.binds?.bound===3311&&r.binary===runs[0].binary&&r.entryWorker!=null&&r.entryFrame!=null))return ''
 const rows=[['off','Synchronous'],['twins','Companions only'],['both','Depth + companions']].map(([key,title])=>{
  const pair=runs.filter(r=>r.depthPaging===key)
  if(pair.length!==2)return ''
  const mean=k=>(pair[0][k]+pair[1][k])/2
  return `<tr><td>${title}</td><td>${show(mean('entryFrame'))} ms</td><td>${show(mean('entryWorker'))} ms</td><td>${pair.map(r=>`<button class="link" data-run="${r.id}">${time(r.id)}</button>`).join(' · ')}</td></tr>`
 })
 return `<section class="panel"><h2>Phase 2 · Depth texture paging</h2>
 <p class="info">Two warm launches per setting with 3,311 pipelines bound before launch. The worker column measures the last reported wait inside the entry frame. Select a time to inspect a run.</p>
 <div class="scroll"><table><thead><tr><th>Asynchronous paging</th><th>Mean entry frame</th><th>Mean worker wait</th><th>Local runs</th></tr></thead><tbody>${rows.join('')}</tbody></table></div></section>`
}
const series=[
 ['Private commit','GiB',1024],['Resident RAM','GiB',1024],['Dedicated GPU','GiB',1024],
 ['Available RAM','GiB',1024],['Free commit','GiB',1024],['Chaser writes','MiB/s',1],
 ['All drive writes','MiB/s',1],['Pages out','pages/s',1]
]
function telemetry(r){
 const samples=r.timeline
 if(!samples?.length)return '<section class="panel">No memory samples for this run.</section>'
 const end=samples.at(-1)[0]||1
 const plots=series.map(([name,unit,scale],i)=>{
  const values=samples.flatMap(row=>row[i+1]==null?[]:[row[i+1]])
  if(!values.length)return ''
  const peak=Math.max(...values)
  let path='',prev=null
  for(const row of samples){
   const v=row[i+1]
   if(v==null){prev=null;continue}
   const x=(600*row[0]/end).toFixed(2),y=(74-68*v/(peak||1)).toFixed(2)
   path+=(prev==null||row[0]-prev>10?'M':'L')+x+','+y+'h0.01'
   prev=row[0]
  }
  return `<article style="--series:${colors[i%4]}"><div class="between"><strong>${name}</strong><span><b data-value="${i}"></b> ${unit}</span></div>
   <svg viewBox="0 0 600 80" preserveAspectRatio="none" aria-label="${name} in ${unit}"><path d="${path}" fill="none" stroke="var(--series)" stroke-width="1.8" stroke-linecap="round" vector-effect="non-scaling-stroke"/></svg>
   <div class="between"><small>0:00</small><small>Peak ${show(peak/scale,2)} ${unit}</small><small>${clock(end)}</small></div></article>`
 }).join('')
 return `<section class="panel"><div class="between"><h2>Resources over time</h2><output id="sample-time" for="sample"></output></div>
 <input id="sample" type="range" min="0" max="${samples.length-1}" value="${samples.length-1}" aria-label="Sample time">
 <div class="history">${plots}</div>
 <p class="info">Move the slider or point at a chart to inspect the same moment across all panels. Each chart starts at zero and scales to its peak. Gaps indicate missing samples. Process writes include buffered I/O. Drive and paging counters include every application.</p></section>`
}
function sampleAt(index){
 const rows=run.timeline,row=rows[index]
 $('#sample').value=index
 $('#sample-time').textContent=clock(row[0])+' elapsed'
 $('.history').style.setProperty('--cursor',100*row[0]/(rows.at(-1)[0]||1)+'%')
 for(const b of $$('[data-value]')){
  const i=+b.dataset.value
  b.textContent=row[i+1]==null?'—':show(row[i+1]/series[i][2],2)
 }
}
function adaptiveHistory(){
 const runs=data.runs.filter(r=>r.adaptive).slice(0,4)
 if(!runs.length)return ''
 const margins=data.runs.filter(r=>r.observer?.resources?.lost===0).flatMap(r=>r.observer.blockedSlackUs||[])
 const table=key=>`
 <div class="scroll"><table><thead><tr><th>Run</th><th>Clear streak</th><th>Scored offers</th><th>Stayed clear</th><th>≥40 ms</th><th>Pipeline busy / wait</th><th>Memory</th><th>Outside / missing</th></tr></thead><tbody>
 ${runs.map(({id,adaptive:a})=>a.valid?a[key].map(p=>`<tr><td>${pretty(id)}</td><td>${p.clean} frames</td><td>${p.offers}</td><td>${p.clear}</td><td>${p.late}</td><td>${p.pipeline}</td><td>${p.memory}</td><td>${p.incomplete}</td></tr>`).join(''):`<tr><td>${pretty(id)}</td><td colspan="7">Missing or inconsistent decision blocks</td></tr>`).join('')}
 </tbody></table></div>`
 return `<section class="panel"><h2>Phase 12 · Optional compilation</h2>
 <p class="info">After a clear streak, would the next three native intervals stay clear? Each row uses the same non-overlapping periods. Only the 15-frame rule ran live. No jobs were queued. Clear periods do not prove CPU headroom or avoided waits.</p>
 ${table('policies')}
 ${runs.filter(r=>r.observer?.pairs).map(({id,observer:o})=>{
  const p=o.pairs
  if(!p.events||p.lost!==0||o.resources?.lost!==0)return `<p class="info">${pretty(id)} · Incomplete pipeline pair trace</p>`
  if(p.forecast){
   const f=p.forecast
   const names={family:'Shader family',transition:'Draw order',recurring:'Earlier waits',context:'Family after route cue',revisit:'Earlier wait after route cue',late:'Late registration',neighbor:'Registration neighbor',combined:'Both cues · shared budget'}
   return `<h3>${pretty(id)} · First-use predictions</h3>
   <p class="info">${p.bases} registered bases · ${f.blocked} blocked first uses · ${f.new_blocked} unseen in training · ${show(p.catalogUs/1000,1)} ms to save the catalog at shutdown</p>
   <div class="scroll"><table><thead><tr><th>Rule</th><th>Used / pool</th><th>Blocked in pool</th><th>Simulated</th><th>Unused</th><th>Already ready</th><th>Late</th><th>Conflict</th><th>Unknown</th><th>Possible</th><th>Near ≥40 ms</th></tr></thead><tbody>
   ${Object.entries(f.policies).map(([k,x])=>`<tr><td>${names[k]}</td><td>${x.used} / ${x.pool}</td><td>${x.pool_misses}</td><td>${x.picks}</td><td>${x.unused}</td><td>${x.redundant}</td><td>${x.late}</td><td>${x.conflict}</td><td>${x.unknown}</td><td>${x.possible}</td><td>${x.near_slow}</td></tr>`).join('')}
   </tbody></table></div><p class="info">Each rule runs independently in replay. A possible hit near a slow interval does not establish a frame-time saving.</p>`
  }
  return `<p class="info">${pretty(id)} · ${p.events} pipeline and worker events · ${show(p.bytes/1048576,1)} MiB buffer<br>Tracked first uses · ${p.uses?.map(u=>u.kind+' at '+u.frame+' · '+(u.ready?'ready'+(u.leadUs==null?'':' '+show(u.leadUs/1000,1)+' ms early'):'unready · '+show(u.waitUs/1000,2)+' ms longest wait')).join('<br>')||'none recorded'}</p>`
 }).join('')}
 ${runs.filter(r=>r.observer?.retry).map(({id,observer:o})=>o.retry.map(x=>
  x.lost!==0||o.resources?.lost!==0||!x.samples?`<p class="info">${pretty(id)} · Incomplete retry trace</p>`:
  `<p class="info">${pretty(id)} · Retry after ${x.recovery} clear frames · ${x.blocked} blocked hints · ${x.picks} simulated jobs · ${x.timely} on time (${x.unique} missed by both predictors) · ${show(x.wait_us/1000,2)} ms associated waits, no measured savings<br>Unused ${x.unused} · already ready ${x.ready} · late ${x.late} · conflicts ${x.conflict} · unknown ${x.unknown} · list limit vetoed ${x.extra} otherwise clear intervals of ${x.samples} sampled</p>`
 ).join('')).join('')}
 ${runs.filter(r=>r.adaptive.valid&&r.adaptive.longestMemory).map(({id,adaptive:a})=>{
  const m=a.longestMemory
  return `<p class="info">${pretty(id)} · memory pressure periods ${a.memoryRuns} · longest at intervals ${m.first}–${m.last} (${m.count} intervals) · ${m.resumed?'next offer after '+(m.resumed-m.last)+' intervals':'no later offer recorded'}</p>`
 }).join('')}
 <details><summary>Longer jobs · next 18 intervals (about 600 ms at 30 FPS)</summary>${table('extended')}</details>
 ${margins.length?`<p class="info">Historical mask waits ≥50 ms with a blocked hint and known timing · ${margins.length}. Optimistic time left to start compilation after eligibility · ${margins.slice(0,8).map(x=>show(x/1000,1)+' ms').join(', ')}. Negative values were already too late. Worker availability after each hint is unknown.</p>`:''}
 ${runs.filter(r=>r.adaptive.valid).map(({id,adaptive:a})=>`<p class="info">${pretty(id)} · ${a.frames} intervals · sampling mean / peak ${a.meanUs} / ${a.peakUs} µs excluding logging · ${a.shutdown?`${show(a.shutdown.bufferBytes/1024,1)} KiB buffer · ${show(a.shutdown.flushUs/1000,1)} ms shutdown flush`:'early trace with live logging, exclude from timing comparisons'}<br>Veto frames · ${Object.entries(a.reasons).map(([k,v])=>k+' '+v).join(' · ')||'none'}</p>`).join('')}
 <p class="info">Reasons can overlap. Outside includes startup and fewer than 500 draws. Missing readings block offers. Only complete blocks of 60 intervals are logged. Offers with an unfinished outcome period are excluded.</p></section>`
}
function observerHistory(){
 const runs=data.runs.filter(r=>r.observer).slice(0,6)
 if(!runs.length)return ''
 const latest=runs.find(r=>r.observer.resources?.lost===0&&r.observer.warmup)
 const w=latest?.observer.warmup,s=latest?.observer.resources,hints=latest?.observer.hints
 const slow=latest?.observer.slowPeak
 const plan=runs.find(r=>r.observer.resources?.lost===0&&r.observer.graphics&&r.observer.mask)
 const blocking=runs.filter(r=>r.observer.resources?.lost===0&&r.observer.blocking)
 const comparisons=[]
 if(latest?.observer.next&&latest.observer.ahead)comparisons.push(['Pressure checked',latest.observer])
 if(data.horizons)comparisons.push(['History only',data.horizons])
 return `<section class="panel"><h2>Phase 7 · Adaptive Observer</h2>
 <p class="info">The observer replays first masked draws at shutdown. Next-key accuracy includes warm keys. Timely estimates exclude ready keys and require enough lead for the observed compile. The observer never queues real work.</p>
 ${latest?`<p class="info"><strong>${pretty(latest.id)}</strong> · ${w.preloaded} preloads · ${w.wait_frames} frames with mask waits · ${w.blocked} of ${w.decisions} decisions blocked by workload or pressure · ${show(s.buffer_bytes/1048576,2)} MiB event buffer · ${show(s.history_bytes/1024,1)} KiB history
 ${w.busy!=null?`<br>Blocked decisions · ${w.busy} busy or starting up · ${w.memory} RAM or commit limit · ${w.card} GPU pressure`:''}
 ${latest.observer.repeatUnused?`<br>Of the unused Markov proposals, ${latest.observer.repeatUnused} also went unused in an earlier trace.`:''}
 ${w.demanded&&w.demanded===w.ready?'<br>All demanded masks were ready. This run cannot establish how many stalls the observer could prevent.':''}</p>`:''}
 ${s?.intervals?`<p class="info">Capture hooks reached 50 µs in ${s.over_50us} of ${s.intervals} present intervals. Peak · ${show(s.peak_ns/1000,3)} µs on frame ${s.peak_frame}.${slow?` Among frames of at least 66 ms, the largest hook total was ${show(slow.ns/1000,3)} µs on frame ${slow.frame} (${show(slow.ms,2)} ms).`:''} Hook times can overlap across threads.</p>`:''}
 <div class="scroll"><table><thead><tr><th>Local run</th><th>Training runs</th><th>Ready / demanded</th><th>Method</th><th>Next correct</th><th>Proposed</th><th>Timely est.</th><th>Covered frames est.</th><th>Late</th><th>Miss</th><th>Unused</th><th>Redundant</th><th>Unknown</th><th>Lead · ms</th><th>Capture · µs/frame</th></tr></thead><tbody>
 ${runs.map(r=>{
   const o=r.observer,w=o.warmup,s=o.resources
   const link=`<button class="link" data-run="${r.id}">${pretty(r.id)}</button>`
   if(!w||!s||s.lost!==0||!o.markov||!o.frequency)return `<tr><td>${link}</td><td colspan="14">Incomplete trace${s?.lost?' · '+s.lost+' dropped events':''}</td></tr>`
   return ['markov','frequency'].map(k=>{
     const p=o[k]
     return `<tr><td>${link}</td><td>${w.runs}</td><td>${w.ready} / ${w.demanded}</td><td>${k==='markov'?'Markov':'Frequency'}</td><td>${w.runs?p.next_correct+' / '+w.demanded:'—'}</td>
     <td>${p.proposed??'—'}</td><td>${p.timely_est??'—'}</td><td>${s.intervals!=null?(p.frames_est??'—'):'—'}</td>
     ${['late','miss','unused','redundant','unknown'].map(field=>`<td>${p[field]??'—'}</td>`).join('')}
     <td>${o.leadMs?.[k]??'—'}</td><td>${s.frames?show(s.hook_us/s.frames,2):'—'}</td></tr>`
   }).join('')
 }).join('')}</tbody></table></div>
 <p class="info">A covered frame requires timely forecasts for every measured blocking mask on that frame. Other work can still delay it. Lead is the median time from proposal to first use in the logged sample. Capture measures event hooks only. These diagnostic runs stay out of automatic build comparisons.</p>
 ${blocking.length?`<h3>First uses with measured mask waits</h3>
 <p class="info">Each logged mask counts once. The hint check compares the gap to the observed compile duration if capacity was available. Earlier waits can lengthen that gap. A fit alone cannot establish that the worker could have finished a whole group in time.</p>
 <div class="scroll"><table><thead><tr><th>Local run</th><th>No prior hint</th><th>No spare capacity</th><th>Too little lead</th><th>Gap fits</th><th>Unknown</th><th>Markov timely est.</th><th>Covered wait frames est.</th></tr></thead><tbody>
 ${blocking.map(({id,observer:o})=>`<tr><td>${pretty(id)}</td>${['absent','blocked','short','fit','unknown'].map(k=>`<td>${o.blocking[k]}</td>`).join('')}<td>${o.markov?.timely_est??'—'}</td><td>${o.resources.intervals!=null?(o.markov?.frames_est??'—'):'—'} / ${o.warmup?.wait_frames??'—'}</td></tr>`).join('')}
 </tbody></table></div>`:''}
 ${plan?`<h3>Related pipelines · ${pretty(plan.id)}</h3>
 <p class="info">The shortlist was selected before launch. The observer simulated a single worker when a base was available and pressure allowed it. These counts cover only shortlisted keys. They can overlap with the mask forecasts above.</p>
 <div class="scroll"><table><thead><tr><th>Kind</th><th>Candidates</th><th>Proposed</th><th>Unused</th><th>Already ready</th><th>Timely est.</th><th>Late</th><th>Miss</th><th>Unknown</th></tr></thead><tbody>
 ${['graphics','mask'].map(k=>`<tr><td>${k==='graphics'?'Graphics':'Mask'}</td>${['candidates','proposed','unused','ready','timely_est','late','miss','unknown'].map(f=>`<td>${plan.observer[k][f]??'—'}</td>`).join('')}</tr>`).join('')}
 </tbody></table></div>`:''}
 ${hints?`<h3>Mask commands recorded before use</h3>
 <p class="info">${hints.matched} of ${w.demanded} masks had a recording hint by the first draw. Median lead · ${hints.median_us==null?'—':show(hints.median_us/1000,3)+' ms'}. The gap covered the observed compile time for ${hints.fits} masks. Of those, ${hints.spare_fits} had spare capacity at the hint. Unused hints · ${hints.unused}.</p>
 <p class="info">Of ${hints.unseen} masks absent from prior sequences, ${hints.unseen_hints} had a hint by first use. The observer deferred ${hints.deferred} repeated guesses and later saw demand for ${hints.later_used} of them.</p>`:''}
 ${comparisons.length?`<h3>Offline timing check</h3>
 <p class="info">These checks include warm masks. Enough lead means the gap before use covered the observed compile duration. The pressure check uses the latest complete trace and requires an eligible base and spare capacity. The history check replays the last stored sequence without those constraints.</p>
 <div class="scroll"><table><thead><tr><th>Test</th><th>Learned successor</th><th>Forecasts</th><th>Used within 1 s</th><th>Of those, enough lead</th></tr></thead><tbody>
 ${comparisons.map(([test,results])=>[['Next mask',results.next],['First mask after 33.33 ms',results.ahead],['One of two · 33.33 ms to 1 s',results.window],['One of two · 250 ms to 1 s',results.early]]
 .filter(([,h])=>h).map(([label,h])=>`<tr><td>${test}</td><td>${label}</td><td>${h.proposed}</td><td>${h.near}</td><td>${h.fits}</td></tr>`).join('')).join('')}
  </tbody></table></div>
  ${data.horizons?.longLead?`<p class="info">History only · With a 33.33 ms minimum, ${data.horizons.longLead.window} of ${data.horizons.window.proposed} forecasts had 500 ms to 1 s of lead. With a 250 ms minimum, ${data.horizons.longLead.early} of ${data.horizons.early.proposed} did. This check measures lead independently of compile duration.</p>`:''}`:''}</section>`
}
function shaderHistory(){
 const runs=data.runs.filter(r=>r.shaders).slice(0,12)
 if(!runs.length)return ''
 return `<section class="panel"><h2>Shader warm-up history</h2>
 <p class="info">Latest startup batches across profiles. Shader cache hits and translations count shader lookups. Slow keys count distinct pipeline waits ≥50 ms across the run. New means first seen waiting in the available logs. Repeat means seen in an earlier run. Several workers can wait on one key.</p>
 <div class="scroll"><table><thead><tr><th>Local run</th><th>Build</th><th>Warm-up · ms</th><th>Pipelines done / queued</th><th>Cache hits</th><th>Translated</th><th>Wait messages</th><th>New / repeat</th><th>Peak wait · ms</th></tr></thead><tbody>
 ${runs.map(r=>`<tr><td><button class="link" data-run="${r.id}">${pretty(r.id)}</button></td><td>${r.binary||'—'}</td><td>${r.warm??'—'}</td><td>${r.shaders.done} / ${r.shaders.queued}</td><td>${r.shaders.hits}</td><td>${r.shaders.translated}</td><td>${r.waits}</td><td>${r.slowKeys?.new??0} / ${r.slowKeys?.repeat??0}</td><td>${r.slowKeys?.peak??"—"}</td></tr>`).join('')}</tbody></table></div></section>`
}
function regressionPanel(){
 const result=data.comparison
 if(!result)return '<section class="panel"><h2>Automatic build comparison</h2><p class="info">Waiting for complete, matched 235-second benchmark replays on two different binaries. Diagnostics, interrupted runs and earlier logs without a recorded cap are excluded.</p></section>'
 const {candidate,reference,metrics,runs}=result
 const enough=runs.every(ids=>ids.length>=3)
 const alerts=Object.values(metrics).filter(m=>m[2]).length
 const rows=Object.entries(metrics).map(([k,[a,b,flag]])=>{
  const name={fps:'Rendered FPS',p99:'Worst p99 · ms',longest:'Longest frame · ms'}[k]
  return `<tr><td>${name}</td><td>${show(a,2)}</td><td>${show(b,2)}</td><td>${b>a?'+':''}${show(b-a,2)}</td><td style="color:var(--${flag?'orange':'muted'})">${flag?'Investigate':enough?'Within threshold':'Collecting runs'}</td></tr>`
 }).join('')
 const links=runs.map((ids,i)=>`<p class="info">${i?'Candidate':'Reference'} · ${ids.map(id=>`<button class="link" data-run="${id}">${pretty(id)}</button>`).join(' · ')}</p>`)
 return `<section class="panel"><div class="between"><h2>Automatic build comparison</h2><span class="tag">${enough?alerts+' regression flags':'Preliminary'}</span></div>
 <p class="info">Latest matched benchmark builds · Medians of up to five replays per binary · Complete windows 55–201 seconds into the 3D sequence</p>
 <div class="scroll"><table><thead><tr><th>Metric</th><th>${reference}</th><th>${candidate}</th><th>Change</th><th>Review</th></tr></thead><tbody>${rows}</tbody></table></div>
 ${links.join('')}<details><summary>How regression flags work</summary><p>At least three matching runs per build are required. A flag needs both thresholds. FPS falls by 2% and 0.5 FPS, worst p99 rises by 10% and 4 ms, or the longest frame rises by 20% and 20 ms. These are screening thresholds. Background load, cache state and scene timing can change the result.</p></details></section>`
}
function trends(){
 return `<div class="title">${select('session',run)}<a class="link" href="#overview">Session details →</a></div>
${telemetry(run)}${regressionPanel()}${adaptiveHistory()}${observerHistory()}${shaderHistory()}`
}
function shutdownChecks(){
 const runs=data.runs.filter(r=>r.suspend).slice(0,6)
 if(!runs.length)return ''
 const rows=runs.map(r=>{
  const s=r.suspend
  return `<tr><td><button class="link" data-run="${r.id}">${pretty(r.id)}</button></td><td>${r.binary||'—'}</td><td>${s.constraints==null?'—':s.constrained+' / '+s.constraints}</td><td>${s.completed} / ${s.routines}</td><td>${s.elapsedMs??'—'}</td><td>${s.limitMs}</td><td>${s.store||'—'}</td><td>${r.end}</td></tr>`
 })
 return `<section class="panel"><h2>Phase 5 · Shutdown</h2>
 <p class="info">Latest suspend attempts. A successful process exit can still hide a callback timeout. Select a run to inspect its session details.</p>
 <div class="scroll"><table><thead><tr><th>Local run</th><th>Binary</th><th>Constrain</th><th>Suspend</th><th>Elapsed · ms</th><th>Deadline · ms</th><th>Save store</th><th>Outcome</th></tr></thead><tbody>${rows.join('')}</tbody></table></div></section>`
}
function roadmap(){
 const examples=[
  ['20261212-223944-913',4330,'Reflex Boost · Upload recording'],
  ['20261212-220109-910',4128,'Preset M · Transfers'],
  ['20261212-213927-225',4135,'Ultra Quality · Texture upload'],
  ['20261212-211633-328',4246,'Phase 4 · Texture upload'],
  ['20261212-195724-473',2897,'4K · RT on · 1792 MiB'],
  ['20261212-200130-722',2987,'4K · RT off · 1792 MiB'],
  ['20261212-194831-973',2985,'4K · Texture resolution'],
  ['20261212-193845-747',4453,'Graphics pipeline wait'],
  ['20261212-193845-747',4446,'GPU wait'],
  ['20261212-193028-896',3239,'Texture resolution spike'],
  ['20261212-191303-241',6472,'Late graphics pipeline'],
  ['20261212-190855-296',4110,'Pipeline and quad mask'],
  ['20261212-190855-296',4124,'Second quad mask'],
  ['20261212-190108-420',3395,'Texture resolution'],
  ['20261212-185642-553',2979,'Texture recording'],
  ['20261212-182219-232',574,'Final depth paging'],
  ['20261212-181105-020',604,'Synchronous depth'],
  ['20261212-171224-892',572,'Original binds'],
  ['20261212-171316-020',566,'Startup binds'],
  ['20261212-172244-568',899,'Early worker wait'],
  ['20261212-165726-257',571,'Driver sample'],
  ['20261212-164935-771',4381,'New pipeline'],
  ['20261212-164539-756',579,'3D entry'],
  ['20261212-152521-998',4839,'Pipeline wait'],
  ['20261212-135751-023',4586,'Submission stall'],
  ['20261212-142704-498',4164,'Mip uploads'],
  ['20261212-143109-794',4014,'GPU wait & transfers'],
  ['20261212-144620-756',788,'Shader variant wait'],
  ['20261212-144224-328',4345,'Texture resolution']
 ].map(([id,frame,title])=>{
  const session=data.runs.find(r=>r.id===id)
  const index=session?.stalls.findIndex(s=>s[0]===frame)
  return index>=0?`<button data-example="${id}" data-index="${index}">${title} · ${show(session.stalls[index][1])} ms ↗</button>`:''
 }).join('')
 const items=[
 ['Phase 4','Visual fidelity','Keep M Quality at 30 FPS. Phase 8 now tracks the first world frame, launch time and the next 120 frames separately. Use Compare to check the effect of startup reserves.','Frame generation','Investigate the drop in rendered FPS with 2× generation. Match preset, scene, window focus and Reflex, then compare GPU time, presentation waits and VRAM headroom.'],
 ['Phase 5','Stability and polish','Shutdown now delivers the constrained notification before suspend. Check both callback counts, the deadline and the save store below. Use Restart review in Overview to inspect each checkpoint and mission transition.','Main profile','The M Quality 30 FPS profile overlaps large buffer index updates. Remaining work includes GPU waits during some restarts and shared trigger artwork in driving tutorials.'],
 ['Phase 6','Chaser Lab','Open Trends for matched build medians, regression flags, shader warm-up history, memory and disk writes.','Freeze analysis','Open a slow frame in Overview. Complete stage traces show the shared timeline. Expand slow command-list operations for overlapping worker calls when GPU timings are available.']
 ]
 return `<p class="info"><strong>Project goal</strong> · Chasing maximum stability and performance across medium/lower-end systems</p>
 <div class="plans">${items.map(([state,a,b,c,d],i)=>`<article class="panel"><div class="eyebrow" style="color:${colors[[1,0,2][i]]}">${state.toUpperCase()}</div><div class="section"><h3>${a}</h3><p>${b}</p></div><div class="section"><h3>${c}</h3><p>${d}</p></div></article>`).join('')}</div>
 ${shutdownChecks()}
 ${memoryChecks()||memoryPanel(data.runs.find(r=>r.storage?.seconds&&!r.diagnostics)||{})}
 ${streamingChecks()}
 ${portwatchChecks()}
 ${phaseTwoChecks()}
 ${depthComparison()}
 ${['171224-892','171316-020','171403-330','171450-677'].every(id=>data.runs.some(r=>r.id==='20261212-'+id))?`<section class="panel"><h2>Phase 2 · First pipeline bind</h2>
 <p class="info">With startup binds off, the first 3D frames took 475.5 and 449.3 ms. With them on, they took 399.6 and 407.2 ms. Recording 3,311 binds at startup took 118–121 ms. These four diagnostic launches measure the transition only.</p>
 <p class="info">The two longer repeats averaged 30.01 and 30.00 rendered FPS in the 3D range. Their longest frames in that range took 45.1 and 52.9 ms. Loading still had longer pauses. Six workers gave no improvement over eight.</p></section>`:''}
 <section class="panel"><h2>Experiments from <a class="link" href="https://github.com/larpcity/larpcity-neo/releases/tag/neo-t7" target="_blank" rel="noopener noreferrer">LarpCity Neo Test 7 ↗</a></h2>
 <p class="info">Chaser already creates mip textures ahead of upload. Its new buffer search shortcut preserved first-fit offsets across 10,000 test operations. Test background copies separately and verify synchronization, memory use and image quality before enabling them.</p></section>
 ${examples?`<section class="panel"><h2>Frames under investigation</h2>
 ${data.runs.some(r=>r.id==='20261212-164935-771')?`<p class="info">At 16:49 the startup batch covered all 146 known slow pipelines. Frame #4381 hit a new one and took 323.6 ms. The next launch prepared all 147. Preparing a pipeline does not prove that the scene reused it.</p>`:''}
 ${['185642-553','190108-420'].every(id=>data.runs.some(r=>r.id==='20261212-'+id))?`<p class="info">Phase 3 · Neither replay grew the decoded cache. Frame #2979 spent 46.9 ms recording and closing the upload list, including any immediate submission. Frame #3395 spent 63.4 ms resolving resources for 887 uploads, with zero pages out across that run. Inspect resource creation and waits before changing cache limits again.</p>`:''}
 ${data.runs.some(r=>r.id==='20261212-165726-257')?`<p class="info">At 16:57 a stack sample during frame #571 found all eight command-list workers inside the NVIDIA driver. Six stacks led back to SetPipelineState. Measure the duration of first binds before changing the queue.</p>`:''}
 <p class="info">The 14:42 run held one buffer for 3,887 uploads during startup. Later, frame #4345 spent 29.3 ms resolving textures and 3.2 ms recording copies. A 30 FPS frame has 33.3 ms for all work.</p>
 <p class="info">At 14:46 two workers waited on the same quad mask shader variant around frame #788. Their combined 910 ms of waiting overlapped. The frame took 449 ms. The wait did not recur at the same transition in the 14:50 replay.</p>
 <div class="tablinks">${examples}</div></section>`:''}
 <div class="panel break"><h2>Lab notebook</h2><p class="info">Saved reports reflect the data available when they were written. Run statistics update separately from test logs.</p><div class="tablinks">${data.reports.map(f=>`<a href="../${f}">${label(f.replace(/-\d{4}-\d\d-\d\d.html$/,'').replace(/^chaser-?/,'')||'Overnight')} ↗</a>`).join('')}</div></div>`
}
function render(){
 section=Object.hasOwn(titles,location.hash.slice(1))?location.hash.slice(1):'overview'
 $$('nav a').forEach(a=>a.classList.toggle('on',a.hash==='#'+section))
 $('h1').textContent=titles[section]
 $('#page').innerHTML=section==='roadmap'?roadmap():section==='fidelity'?fidelity():!run?'<section class="panel">No timed Chaser runs yet. Launch a test session to populate this view.</section>':({overview,runs,compare,trends})[section]()
 if(section==='trends'&&$('#sample'))sampleAt(run.timeline.length-1)
 if(section==='runs'&&run){$('#sort').value=sort;results()}
 if(section==='overview'&&run)graph()
}
window.onhashchange=()=>{render();window.scrollTo(0,0)}
window.onresize=graph
$('#refresh').onclick=()=>location.reload()
$('#page').onclick=e=>{
 const image=e.target.closest('.compare')
 if(image){
  const box=image.getBoundingClientRect()
  image.style.setProperty('--at',`${100*(e.clientX-box.left)/box.width}% ${100*(e.clientY-box.top)/box.height}%`)
  image.classList.toggle('zoom')
  return
 }
 if(e.target.closest('#compare-current')){
  second=run
  const others=data.runs.filter(r=>r!==run)
  first=others.find(r=>comparable(r,run)&&!r.diagnostics&&Math.abs(stats(r).seconds-stats(run).seconds)<30)||run
 }
 const b=e.target.closest('button')
 if(!b)return
 if(b.dataset.pair){
  const frames=b.dataset.frames.split(',').map(Number)
  b.dataset.pair.split(',').forEach((id,i)=>views[i]={id,frame:frames[i]})
  $('#page').innerHTML=fidelity()
  return
 }
 if(b.dataset.example)inspect(+b.dataset.index,data.runs.find(r=>r.id===b.dataset.example))
 if(b.dataset.mode){mode=+b.dataset.mode;render()}
 if(b.dataset.trim!==undefined){trim=+b.dataset.trim;render()}
 if(b.dataset.stall!==undefined)inspect(+b.dataset.stall,interval(run))
 if(b.id==='all-stalls')allStalls()
 if(b.dataset.run){run=data.runs.find(r=>r.id===b.dataset.run);location.hash='overview';render();window.scrollTo(0,0)}
 if(b.id==='more'){listLimit+=20;results()}
}
$('#page').onchange=e=>{
 if(e.target.matches('[data-pick]')){
  const {side,pick}=e.target.dataset
  views[side][pick]=pick==='frame'?Number(e.target.value):e.target.value
  $('#page').innerHTML=fidelity()
  return
 }
 const pick=data.runs.find(r=>r.id===e.target.value)
 if(e.target.id==='session')run=pick
 else if(e.target.id==='Reference')first=pick
 else if(e.target.id==='Candidate')second=pick
 else if(e.target.id==='sort'){sort=e.target.value;results();return}
 else return
 render()
}
$('#page').onpointermove=e=>{
 const svg=e.target.closest('.history svg')
 if(!svg||e.pointerType==='touch')return
 const box=svg.getBoundingClientRect(),rows=run.timeline
 const at=(e.clientX-box.x)/box.width*rows.at(-1)[0]
 sampleAt(rows.reduce((best,row,i)=>Math.abs(at-row[0])<Math.abs(at-rows[best][0])?i:best,0))
}
$('#page').oninput=e=>{
 if(e.target.id==='sample')sampleAt(+e.target.value)
 if(e.target.id==='search'){filter=e.target.value;listLimit=20;results()}
 if(e.target.matches('.slider'))e.target.closest('section').querySelector('.compare').style.setProperty('--cut',e.target.value+'%')
}
function refresh(){
 if(document.hidden)return
 const script=document.createElement('script')
 script.src='runs.js?at='+Date.now()
 script.onload=script.onerror=()=>script.remove()
 document.body.append(script)
}
document.addEventListener('visibilitychange',refresh)
setInterval(refresh,30000)
