import {t} from '../i18n';
import {useEffect,useRef,useState} from 'react';
import type {MediaSession} from '../types';
import {RemoteClient,RemoteError,type RemoteState,type RemoteHistory} from './client';
import {RemoteLibrary} from './RemoteLibrary';
import {Glyph} from './Glyph';
import {TrackWaveform} from '../TrackWaveform';

type Pair={id:string;secret:string;code:string};
type Config={room?:string};
type Pairing={invite?:string;start?:{name:string;retryKey:string};pair?:Pair;expires:number};
const pairingKey='sidewidget.remote.pairing';
const pairingLifetime=5*60*1000;

function restorePairing():Pairing|undefined{
 try{
  const saved=JSON.parse(sessionStorage.getItem(pairingKey)??'null') as Pairing|null;
  if(!saved||!Number.isFinite(saved.expires)||saved.expires<=Date.now()||saved.expires>Date.now()+pairingLifetime)return;
  if(saved.invite&&!/^[a-f0-9]{64}$/i.test(saved.invite))return;
  if(saved.start&&typeof saved.start.name==='string'&&saved.start.name.length<=60&&/^[a-f0-9]{64}$/i.test(saved.start.retryKey))
   return {invite:saved.invite,start:saved.start,expires:saved.expires};
  if(saved.invite)return {invite:saved.invite,expires:saved.expires};
  const pair=saved.pair;
  if(pair&&/^[a-f0-9]{32}$/i.test(pair.id)&&/^[a-f0-9]{64}$/i.test(pair.secret)&&/^\d{6}$/.test(pair.code))return saved;
 }catch{ /* Pairing still works with storage disabled. */ }
}

function savePairing(value?:Pairing){
 try{
  if(value)sessionStorage.setItem(pairingKey,JSON.stringify(value));
  else sessionStorage.removeItem(pairingKey);
 }catch{ /* Keep the pending request in memory. */ }
}
type PlayerSelection={id:string;uniqueSource?:string;manual?:boolean};
function time(seconds:number){const n=Math.max(0,Math.floor(seconds));return `${Math.floor(n/60)}:${String(n%60).padStart(2,'0')}`;}

export function RemotePlayer({state,connected,busy,send,selected,onSelect,initialTrackUrl='',historyOpen=false,onHistoryChange}:{state?:RemoteState;connected:boolean;busy:boolean;send:(body:object)=>void|Promise<boolean>;selected:string;onSelect:(id:string)=>void;initialTrackUrl?:string;historyOpen?:boolean;onHistoryChange?:(value:boolean)=>void}){
 const sessions=state?.media.sessions??[];
 const playing=sessions.filter(session=>session.playing);
 const choices=playing.length?playing:sessions;
 const needsChoice=playing.length>1&&!playing.some(session=>session.id===selected);
 const track=sessions.find(s=>s.id===selected);
 const audio=track?state?.audio.sources?.[track.id]:undefined;
 const volumeLabel=track?t("Громкость: {name}",{name:playerName(track)}):t("Громкость источника");
 const waveform=track?.waveform;
 const levels=track&&waveform&&waveform.title===track.title&&waveform.artist===track.artist&&waveform.durationSeconds===track.durationSeconds?waveform.levels:undefined;
 const disabled=!connected||busy;
 const playbackDisabled=disabled||state?.permissions?.playback===false;
 const volumeDisabled=disabled||state?.permissions?.volume===false;
 const action=(command:string,positionSeconds?:number)=>track?send({command,id:track.id,...positionSeconds===undefined?{}:{positionSeconds}}):undefined;
 const canQueue=state?.permissions?.tracks??state?.canOpenTrack;
 const idleLaunch=connected&&canQueue&&!sessions.length;
 return <>
  {sessions.length>1||sessions.length>0&&!track
   ?<label className="source-picker">{t("Проигрыватель")}<select value={track?selected:''} disabled={playbackDisabled||playing.length===1} onChange={e=>onSelect(e.target.value)}>{!track&&<option value="" disabled>{t("Выберите доступный источник")}</option>}{choices.map(s=><option key={s.id} value={s.id}>{playerName(s)} — {s.tabTitle||s.title||t("Без названия")}</option>)}</select></label>
   :track&&<p className="source-picker">{playerName(track)}{track.tabTitle&&` — ${track.tabTitle}`}</p>}
  {!idleLaunch&&<div className={`remote-art${!connected?' stale':''}`}>{track?.artwork?<img src={track.artwork} alt={t("Обложка альбома")}/>:<Glyph name="music" size={72}/>}</div>}
  <div className="remote-track"><h1>{track?.title||(sessions.length?t("Выберите проигрыватель"):state?t("Сейчас ничего не играет"):t("Подключаемся к ПК"))}</h1><p>{track?.artist||(track?t("Исполнитель не указан"):idleLaunch?t("Управление появится после запуска музыки"):t(state?.media.message||"Откройте Яндекс Музыку на компьютере."))}</p>{!connected&&state&&<p className="stale-note">{t("Последнее полученное состояние")}</p>}</div>
  {!idleLaunch&&<>
  {track?.positionSeconds!=null&&track.durationSeconds!=null&&track.durationSeconds>0?<RemoteSlider key={JSON.stringify([track.id,track.title,track.artist,track.durationSeconds])} label={t("Позиция воспроизведения")} value={track.positionSeconds} max={track.durationSeconds} step={1} disabled={playbackDisabled||!track.canSeek} commit={v=>action('seek',v)} timeline levels={levels}/>:<p className="remote-time">{track?t("Плеер не передал время трека"):t("Управление появится после запуска музыки")}</p>}
  <div className="remote-controls">
   <button className="square-icon-button" aria-label={t("Предыдущая композиция")} disabled={playbackDisabled||!track?.canPrevious} onClick={()=>action('previous')}><Glyph name="previous"/></button>
   <button className="square-icon-button remote-play" aria-label={track?.playing?t("Пауза"):t("Воспроизвести")} disabled={playbackDisabled||!track||(track.playing?!track.canPause:!track.canPlay)} onClick={()=>action(track?.playing?'pause':'play')}><Glyph name={track?.playing?'pause':'play'}/></button>
   <button className="square-icon-button" aria-label={t("Следующая композиция")} disabled={playbackDisabled||!track?.canNext} onClick={()=>action('next')}><Glyph name="next"/></button>
  </div>
  <section className="remote-volume" aria-label={volumeLabel}><div className="volume-heading"><h2>{volumeLabel}</h2><button aria-label={audio?.muted?t("Включить звук"):t("Выключить звук")} disabled={volumeDisabled||!audio} onClick={()=>{if(track&&audio)send({command:'mute',id:track.id,muted:!audio.muted});}}><Glyph name={audio?.muted?'mute':'sound'}/></button></div>
   {track&&audio?<RemoteSlider key={track.id} label={volumeLabel} value={audio.volume} max={state?.audio.volumeLimit??1} disabled={volumeDisabled} commit={v=>send({command:'volume',id:track.id,volume:v})}/>:<p>{t("Громкость недоступна")}</p>}
  </section>
  </>}
  {canQueue&&state&&<RemoteLibrary state={state} disabled={disabled} needsChoice={needsChoice} sourceId={selected||undefined}
   send={send} initialTrackUrl={initialTrackUrl} historyOpen={historyOpen} onHistoryChange={onHistoryChange}/>}
  {canQueue===false&&<p className="source-picker">{t("Владелец ПК может разрешить запуск треков в настройках пульта.")}</p>}
 </>;
}

function RemoteSlider({label,value,max=1,step=.01,disabled,commit,timeline=false,levels=[]}:{label:string;value:number;max?:number;step?:number;disabled:boolean;commit:(v:number)=>void|Promise<boolean>;timeline?:boolean;levels?:number[]}){
 const bounded=Math.min(max,Math.max(0,value));
 const [draft,setDraft]=useState(bounded);
 const editing=useRef(false);const dirty=useRef(false);
 const latest=useRef(bounded);const confirmed=useRef(bounded);
 const pending=useRef<{requested:number;timer?:ReturnType<typeof setTimeout>}|undefined>(undefined);
 confirmed.current=bounded;
 function clearPending(){
  clearTimeout(pending.current?.timer);
  pending.current=undefined;
 }
 useEffect(()=>()=>{clearPending();},[]);
 useEffect(()=>{
  if(pending.current&&Math.abs(bounded-pending.current.requested)<=(timeline?2:step/2))clearPending();
  if(!editing.current&&!pending.current){latest.current=bounded;setDraft(bounded);}
 },[bounded,step,timeline]);
 useEffect(()=>{
  if(!disabled)return;
  editing.current=false;
  dirty.current=false;
  if(!pending.current)setDraft(confirmed.current);
 },[disabled]);
 function done(){
  editing.current=false;
  if(!dirty.current||disabled)return;
  dirty.current=false;
  clearPending();
  const command={requested:latest.current,timer:undefined as ReturnType<typeof setTimeout>|undefined};
  pending.current=command;
  function settle(){
   if(pending.current!==command)return;
   clearPending();
   if(!editing.current)setDraft(confirmed.current);
  }
  void Promise.resolve(commit(command.requested)).then(accepted=>{
   if(accepted===false){settle();return;}
   if(pending.current===command)command.timer=setTimeout(settle,3000);
  },settle);
 }
 function cancel(){editing.current=false;dirty.current=false;setDraft(pending.current?.requested??confirmed.current);}
 const position=Math.min(max,Math.max(0,draft));
 const input=<input type="range" aria-label={label} min={0} max={max} step={step} value={position} disabled={disabled} onPointerDown={()=>{editing.current=true;}} onChange={e=>{editing.current=true;dirty.current=true;latest.current=Math.min(max,Math.max(0,e.target.valueAsNumber));setDraft(latest.current);}} onPointerUp={done} onPointerCancel={cancel} onKeyUp={done} onBlur={done}/>;
 return <label className="remote-slider"><span className="sr-only">{label}</span>
  {timeline?<span className="remote-track-scrubber"><TrackWaveform levels={levels} progress={position/max}/>{input}</span>:input}
  <span className="remote-slider-values">{timeline?<><span>{time(position)}</span><span>{time(max)}</span></>:<span>{Math.round(position*100)}%</span>}</span>
 </label>;
}

export function PhoneRemoteApp(){
 const [client]=useState(()=>new RemoteClient());
 const [historyOpen,setHistoryOpen]=useState(false);
 const [awaitingOrder,setAwaitingOrder]=useState(false);
 const knownHistory=useRef<RemoteHistory|undefined>(undefined);
 function closeHistory(){
  knownHistory.current=undefined;
  setHistoryOpen(false);
  setState(old=>old?.history?{...old,history:undefined}:old);
 }
 const [configError,setConfigError]=useState('');
 const [config,setConfig]=useState<Config>();const [authorized,setAuthorized]=useState(()=>client.hasKey());
 const [state,setState]=useState<RemoteState>();const [connected,setConnected]=useState(false);const [busy,setBusy]=useState(false);
 const [error,setError]=useState('');const [commandError,setCommandError]=useState('');const [notice,setNotice]=useState('');const [selected,setSelected]=useState<PlayerSelection>();const [refresh,setRefresh]=useState(0);
 const [link]=useState(()=>new URLSearchParams(location.hash.slice(1)));
 const [pending,setPending]=useState<Pairing|undefined>(()=>{
  const invite=link.get('invite');
  if(invite)return {invite,expires:Date.now()+pairingLifetime};
  return client.hasKey()?undefined:restorePairing();
 });
 const pair=pending?.pair;
 const invite=pending?.invite??'';
 const start=pending?.start;
 const pairBusy=!!start;
 const [name,setName]=useState(()=>{
  if(start)return start.name;
  const ua=navigator.userAgent;
  const device=ua.includes('Android')?'Android':/iPhone|iPad|Windows|Macintosh|Linux/.exec(ua)?.[0];
  const browser=/Edg\//.test(ua)?'Edge':/Firefox|Chrome|Safari/.exec(ua)?.[0];
  return [browser,device].filter(Boolean).join(' · ')||'SideWidget';
 });
 const sharedTrack=link.get('track')||'';
 const initialTrackUrl=/^https:\/\/music\.yandex\.ru\/(?:album\/[0-9]{1,20}\/)?track\/[0-9]{1,20}$/.test(sharedTrack)?sharedTrack:'';
 const revision=useRef(0);const sending=useRef(false);
 useEffect(()=>{
  if(link.has('invite')||sharedTrack)history.replaceState(null,'',location.pathname+location.search);
 },[link,sharedTrack]);
 useEffect(()=>{
  savePairing(pending);
  if(!pending)return;
  const timer=setTimeout(()=>{
   setPending(undefined);
   setError(t("Подключение истекло. Отсканируйте новый QR."));
  },Math.max(0,pending.expires-Date.now()));
  return()=>clearTimeout(timer);
 },[pending]);
 useEffect(()=>{
  if(authorized||pair||invite||start)return;
  let active=true;
  let timer:ReturnType<typeof setTimeout>;
  async function load(){
   try{
    const next=await client.request<Config>('/remote/config');
    if(!active)return;
    setConfig(next);setConfigError('');
    if(!next.room)timer=setTimeout(load,5000);
   }catch(e){
    if(!active)return;
    setConfigError((e as Error).message);
    timer=setTimeout(load,3000);
   }
  }
  void load();
  return()=>{active=false;clearTimeout(timer);};
 },[authorized,pair,invite,start,refresh]);
 useEffect(()=>{
  function syncKey(event:StorageEvent){
   if(event.key!=='sidewidget.remote.key'&&event.key!==null)return;
   revision.current++;
   client.reloadKey();closeHistory();setAwaitingOrder(false);
   setConfigError('');setAuthorized(client.hasKey());setPending(undefined);setError('');setCommandError('');setConnected(false);setState(undefined);
   setSelected(undefined);setRefresh(value=>value+1);
  }
  window.addEventListener('storage',syncKey);
  return()=>window.removeEventListener('storage',syncKey);
 },[client]);
 useEffect(()=>{
  if(!authorized)return;
  let active=true;let timer:ReturnType<typeof setTimeout>;let waiting=false;let delay=1000;
  async function poll(){
   if(!active||waiting)return;waiting=true;const version=revision.current;
   try{const next=await client.state(historyOpen?knownHistory.current??true:undefined);
    if(active&&version===revision.current){
     knownHistory.current=next.history;
     if(!next.permissions?.library||!next.permissions.tracks)setHistoryOpen(false);
     setState(next);setConnected(true);if(invite)setPending(undefined);setError('');delay=1000;setSelected(current=>next.media.selectedId===undefined
     ?followPlaying(next.media.sessions,current)
     :next.media.selectedId?{id:next.media.selectedId}:undefined);}}
   catch(e){if(active&&version===revision.current){setConnected(false);setError((e as Error).message);delay=Math.min(10000,delay*2);if(e instanceof RemoteError&&e.status===401){closeHistory();setAuthorized(false);setState(undefined);}}}
   finally{
    waiting=false;
    if(active&&version===revision.current)setAwaitingOrder(false);
    if(active)timer=setTimeout(poll,document.hidden?10000:delay);
   }
  }
  const wake=()=>{clearTimeout(timer);if(!waiting)void poll();};
  void poll();window.addEventListener('online',wake);document.addEventListener('visibilitychange',wake);
  return()=>{active=false;clearTimeout(timer);window.removeEventListener('online',wake);document.removeEventListener('visibilitychange',wake);};
 },[authorized,refresh,historyOpen]);
 useEffect(()=>{
  if(!pair)return;let active=true;let timer:ReturnType<typeof setTimeout>;
  async function poll(){try{
   const result=await client.request<{status:string;token?:string}>('/api/pair/poll',{id:pair!.id,secret:pair!.secret});
   if(!active)return;
   if(result.status==='approved'&&result.token){if(!client.remember(result.token))setNotice(t("Браузер запретил сохранение. После закрытия потребуется новый QR."));setAuthorized(true);setPending(undefined);setError('');return;}
   if(result.status==='denied'){setError(t("Подключение отклонено на ПК. Создайте новый QR."));setPending(undefined);return;}
   setError('');timer=setTimeout(poll,1500);
  }catch(e){if(active){setError((e as Error).message);if(e instanceof RemoteError&&e.status===400)setPending(undefined);else timer=setTimeout(poll,3000);}}}
  void poll();return()=>{active=false;clearTimeout(timer);};
 },[pair]);
 useEffect(()=>{
  if(!start||authorized)return;
  const version=revision.current;
  let active=true;let timer:ReturnType<typeof setTimeout>;
  async function connect(){
   try{
    const next=await client.request<Pair>('/api/pair/start',{invite,...start});
    if(!active||version!==revision.current)return;
    const value={pair:next,expires:Date.now()+pairingLifetime};
    savePairing(value);setPending(value);setError('');
   }catch(e){
    if(!active||version!==revision.current)return;
    setError((e as Error).message);
    if(e instanceof RemoteError&&[400,403,415].includes(e.status))
     setPending(current=>current?.invite?{invite:current.invite,expires:current.expires}:undefined);
    else timer=setTimeout(connect,2500);
   }
  }
  void connect();
  return()=>{active=false;clearTimeout(timer);};
 },[start,invite,authorized]);
 function begin(){
  if(pairBusy)return;
  setConfigError('');setError('');setCommandError('');
  const retryKey=Array.from(crypto.getRandomValues(new Uint8Array(32)),byte=>byte.toString(16).padStart(2,'0')).join('');
  const value={invite,start:{name:name.trim(),retryKey},expires:Date.now()+pairingLifetime};
  savePairing(value);setPending(value);
 }
 useEffect(()=>{
  if(!notice||notice!==t("Трек добавлен в очередь.")&&notice!==t("Трек запущен на ПК."))return;
  const timer=setTimeout(()=>setNotice(''),3000);
  return()=>clearTimeout(timer);
 },[notice]);
 async function send(body:object){
  if(sending.current||awaitingOrder||!connected)return false;sending.current=true;setBusy(true);setError('');setCommandError('');setNotice('');const version=++revision.current;
  try{
   if('command'in body&&body.command==='track')setNotice(t("Запускаем трек…"));
   await client.command(body);
   if(version!==revision.current)return false;
   if('command'in body&&body.command==='track')setNotice(t("Трек запущен на ПК."));
   // Disable stale move targets until the first post-command poll returns.
   revision.current++;
   if('command'in body&&typeof body.command==='string'&&body.command.startsWith('queue.')){
    setAwaitingOrder(true);
    if(body.command==='queue.add')setNotice(t("Трек добавлен в очередь."));
   }
   setRefresh(v=>v+1);return true;
  }catch(e){if(version!==revision.current)return false;setNotice('');setCommandError((e as Error).message);if(!(e instanceof RemoteError)||!e.status||e.status===401)setConnected(false);if(e instanceof RemoteError&&e.status===401){closeHistory();setState(undefined);setAuthorized(false);}setRefresh(v=>v+1);return false;}finally{sending.current=false;setBusy(false);}
 }
 return <div className="remote-shell"><header className="remote-header"><span className="remote-brand"><Glyph name="music" size={22}/>SideWidget</span><span className="remote-connection" role="status">{authorized?(connected?t("Связь с ПК"):t("Нет связи с ПК")):t("Подключение телефона")}</span>
   {authorized&&state?.queue&&<button type="button" className="remote-jump" aria-label={t("Очередь воспроизведения")+' ('+state.queue.tracks.length+')'}
    data-failed={!!state.queue.error} onClick={()=>{
     const list=document.getElementById('remote-library');
     list?.focus({preventScroll:true});list?.scrollIntoView?.({block:'start'});
    }}><Glyph name="queue" size={21}/>{state.queue.tracks.length}</button>}
   </header>
  <main className="remote-main">
    {authorized?<RemotePlayer state={state} selected={selected?.id??''} onSelect={id=>{
     if(state?.media.selectedId!==undefined)void send({command:'select',id});
     else setSelected(followPlayer(state?.media.sessions??[],{id,manual:true}));
    }} connected={connected} busy={busy||awaitingOrder} send={send} initialTrackUrl={initialTrackUrl} historyOpen={historyOpen} onHistoryChange={open=>open?setHistoryOpen(true):closeHistory()}/>:<div className="remote-pair"><Glyph name="phone" size={44}/><h1>{pair?t("Подтвердите на ПК"):t("Музыка на ПК. Пульт — здесь.")}</h1>
     {pair?<><p>{t("Сравните код и нажмите «Разрешить» в SideWidget на компьютере.")}</p><strong className="pair-code">{pair.code}</strong><p>{t("Ожидаем подтверждение…")}</p></>:config?.room?<><p>{config.room}</p><label>{t("Имя устройства")}<input autoComplete="off" disabled={pairBusy} maxLength={60} placeholder={t("Например, ПК Анны")} value={name} onChange={e=>setName(e.target.value)}/></label><button className="remote-button" disabled={pairBusy||!name.trim()} onClick={()=>void begin()}>{pairBusy?t("Подключаем…"):t("Запросить доступ")}</button></>:invite?<><p>{t("Телефон запомнится после первого подтверждения.")}</p><label>{t("Имя телефона")}<input autoComplete="off" disabled={pairBusy} maxLength={60} value={name} onChange={e=>setName(e.target.value)}/></label><button className="remote-button" disabled={pairBusy||!name.trim()} onClick={()=>void begin()}>{pairBusy?t("Подключаем…"):t("Подключить телефон")}</button></>:<><p>{t("Нажмите QR-иконку в карточке музыки SideWidget на ПК. Отсканируйте код или откройте ссылку подключения.")}</p><button onClick={()=>{setError('');setRefresh(v=>v+1);}}>{t("Проверить подключение")}</button></>}
    </div>}
    {(commandError||error||configError)&&<p className="remote-error" role="alert">{t(commandError||error||configError)}</p>}{notice&&<p role="status">{notice}</p>}
    {authorized&&!connected&&<button className="remote-retry" onClick={()=>setRefresh(v=>v+1)}>{t("Подключиться снова")}</button>}
    <footer className="remote-footer"><p>{t("Домашняя сеть · Звук остаётся на ПК")}</p><details><summary>{t("Если ПК недоступен")}</summary><p>{t("Проверьте питание ПК и домашний Wi-Fi. В VPN включите доступ к локальной сети. В Windows разрешите SideWidget в брандмауэре для частной сети. Если IP ПК изменился, откройте новый QR.")}</p></details></footer>
  </main>
 </div>;
}
function playerName(session:MediaSession){
 return session.appName?.trim()||t(session.source||"Проигрыватель");
}

function followPlaying(sessions:MediaSession[],current?:PlayerSelection):PlayerSelection|undefined{
 const playing=sessions.filter(session=>session.playing);
 if(playing.length===1)return followPlayer(sessions,{id:playing[0].id});
 if(playing.length===0)return followPlayer(sessions,current);
 const choice=current?.manual?followPlayer(sessions,current):undefined;
 return playing.some(session=>session.id===choice?.id)?choice:undefined;
}

function followPlayer(sessions:MediaSession[],current?:PlayerSelection):PlayerSelection|undefined{
 const track=current?sessions.find(session=>session.id===current.id):sessions.find(session=>session.playing)??sessions[0];
 if(track){
  const source=track.source;
  return {id:track.id,manual:current?.manual,uniqueSource:source&&sessions.filter(session=>session.source===source).length===1?source:undefined};
 }
 if(!current?.uniqueSource)return current;
 const replacements=sessions.filter(session=>session.source===current.uniqueSource);
 if(replacements.length>1)return {id:current.id};
 return replacements.length===1?{...current,id:replacements[0].id}:current;
}
