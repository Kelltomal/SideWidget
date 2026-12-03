import {t} from '../i18n';
import {useEffect,useRef,useState} from 'react';
import type {MediaSession} from '../types';
import {RemoteClient,RemoteError,type RemoteState} from './client';
import {TrackWaveform} from '../TrackWaveform';

type Pair={id:string;secret:string;code:string};
type Config={room?:string};
type PlayerSelection={id:string;uniqueSource?:string;manual?:boolean};
const paths={play:'m9 5 11 7-11 7Z',pause:'M8 5v14M16 5v14',previous:'M5 5v14m14-14L8 12l11 7Z',next:'M19 5v14M5 5l11 7-11 7Z',music:'M9 18V5l11-2v13M9 5v4l11-2M9 18c0 3-6 3-6 0s6-3 6 0Zm11-2c0 3-6 3-6 0s6-3 6 0Z',sound:'M3 9h4l5-4v14l-5-4H3Zm13-2a7 7 0 0 1 0 10',mute:'M3 9h4l5-4v14l-5-4H3Zm13 0 6 6m0-6-6 6',phone:'M7 2h10v20H7Zm4 17h2',download:'M12 3v12m-5-5 5 5 5-5M4 16v5h16v-5'};
function Glyph({name,size=24}:{name:keyof typeof paths|'add';size?:number}){return <svg width={size} height={size} viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="1.7" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true"><path d={name==='add'?'M12 5v14M5 12h14':paths[name]}/></svg>;}
function time(seconds:number){const n=Math.max(0,Math.floor(seconds));return `${Math.floor(n/60)}:${String(n%60).padStart(2,'0')}`;}

export function RemotePlayer({state,connected,busy,send,selected,onSelect,initialTrackUrl=''}:{state?:RemoteState;connected:boolean;busy:boolean;send:(body:object)=>void|Promise<boolean>;selected:string;onSelect:(id:string)=>void;initialTrackUrl?:string}){
 const sessions=state?.media.sessions??[];
 const playing=sessions.filter(session=>session.playing);
 const choices=playing.length>1?playing:sessions;
 const needsChoice=playing.length>1&&!selected;
 const track=sessions.find(s=>s.id===selected);
 const audio=track?state?.audio.sources?.[track.id]:undefined;
 const volumeLabel=track?t("Громкость: {name}",{name:playerName(track)}):t("Громкость источника");
 const waveform=track?.waveform;
 const levels=track&&waveform&&waveform.title===track.title&&waveform.artist===track.artist&&waveform.durationSeconds===track.durationSeconds?waveform.levels:undefined;
 const disabled=!connected||busy;
 const playbackDisabled=disabled||state?.permissions?.playback===false;
 const volumeDisabled=disabled||state?.permissions?.volume===false;
 const [trackUrl,setTrackUrl]=useState(initialTrackUrl);
 const queueSection=useRef<HTMLElement>(null);
 const action=(command:string,positionSeconds?:number)=>track?send({command,id:track.id,...positionSeconds===undefined?{}:{positionSeconds}}):undefined;
 const source=selected?{id:selected}:{};
 const queue=state?.queue;
 const canQueue=state?.permissions?.tracks??state?.canOpenTrack;
 useEffect(()=>{if(initialTrackUrl&&canQueue)queueSection.current?.scrollIntoView?.({block:'center'});},[initialTrackUrl,canQueue]);
 async function addTrack(){
  const entered=trackUrl;
  if(disabled||needsChoice||!entered.trim())return;
  if(await send({command:'queue.add',trackUrl:entered.trim(),...source})){
   setTrackUrl(current=>current===entered?'':current);
  }
 }
 return <>
  {sessions.length>1||sessions.length>0&&!track
   ?<label className="source-picker">{t("Проигрыватель")}<select value={track?selected:''} disabled={disabled} onChange={e=>onSelect(e.target.value)}>{!track&&<option value="" disabled>{t("Выберите доступный источник")}</option>}{choices.map(s=><option key={s.id} value={s.id}>{playerName(s)} — {s.tabTitle||s.title||t("Без названия")}</option>)}</select></label>
   :track&&<p className="source-picker">{playerName(track)}{track.tabTitle&&` — ${track.tabTitle}`}</p>}
  <div className={`remote-art${!connected?' stale':''}`}>{track?.artwork?<img src={track.artwork} alt={t("Обложка альбома")}/>:<Glyph name="music" size={72}/>}</div>
  <div className="remote-track"><h1>{track?.title||(sessions.length?t("Выберите проигрыватель"):state?t("Сейчас ничего не играет"):t("Подключаемся к ПК"))}</h1><p>{track?.artist||(track?t("Исполнитель не указан"):t(state?.media.message||"Откройте Яндекс Музыку на компьютере."))}</p>{!connected&&state&&<p className="stale-note">{t("Последнее полученное состояние")}</p>}</div>
  {track?.positionSeconds!=null&&track.durationSeconds!=null&&track.durationSeconds>0?<RemoteSlider key={JSON.stringify([track.id,track.title,track.artist,track.durationSeconds])} label={t("Позиция воспроизведения")} value={track.positionSeconds} max={track.durationSeconds} step={1} disabled={playbackDisabled||!track.canSeek} commit={v=>action('seek',v)} timeline levels={levels}/>:<p className="remote-time">{track?t("Плеер не передал время трека"):t("Управление появится после запуска музыки")}</p>}
  <div className="remote-controls">
   <button aria-label={t("Предыдущая композиция")} disabled={playbackDisabled||!track?.canPrevious} onClick={()=>action('previous')}><Glyph name="previous"/></button>
   <button className="remote-play" aria-label={track?.playing?t("Пауза"):t("Воспроизвести")} disabled={playbackDisabled||!track||(track.playing?!track.canPause:!track.canPlay)} onClick={()=>action(track?.playing?'pause':'play')}><Glyph name={track?.playing?'pause':'play'}/></button>
   <button aria-label={t("Следующая композиция")} disabled={playbackDisabled||!track?.canNext} onClick={()=>action('next')}><Glyph name="next"/></button>
  </div>
  <section className="remote-volume" aria-label={volumeLabel}><div className="volume-heading"><h2>{volumeLabel}</h2><button aria-label={audio?.muted?t("Включить звук"):t("Выключить звук")} disabled={volumeDisabled||!audio} onClick={()=>{if(track&&audio)send({command:'mute',id:track.id,muted:!audio.muted});}}><Glyph name={audio?.muted?'mute':'sound'}/></button></div>
   {track&&audio?<RemoteSlider key={track.id} label={volumeLabel} value={audio.volume} max={state?.audio.volumeLimit??1} disabled={volumeDisabled} commit={v=>send({command:'volume',id:track.id,volume:v})}/>:<p>{t("Громкость недоступна")}</p>}
  </section>
  {canQueue&&<section ref={queueSection} className="remote-volume remote-track-queue" aria-label={t("Далее")}>
   <h2>{t("Далее")}</h2>
   <form className="remote-track-form" onSubmit={event=>{event.preventDefault();void addTrack();}}>
    <label>{t("Ссылка на трек Яндекс Музыки")}<input type="url" inputMode="url" required maxLength={1024} value={trackUrl} disabled={disabled} onChange={event=>setTrackUrl(event.target.value)}/></label>
    <button className="remote-button secondary remote-queue-action" type="submit" aria-label={t("Добавить в очередь")} title={t("Добавить в очередь")} disabled={disabled||needsChoice||!trackUrl.trim()}><Glyph name="add" size={22}/></button>
   </form>
   {queue?.tracks.length?<ol className="remote-queue-list">
    {queue.tracks.map(item=>{
     const title=item.title||t("Трек {id}",{id:item.url.split('/').at(-1)??''});
     return <li key={item.id}><span>{title}</span><button className="remote-button secondary remote-queue-action" aria-label={t("Включить сейчас: {track}",{track:title})} title={t("Включить сейчас")} disabled={disabled||needsChoice||Boolean(queue.startingId)} onClick={()=>send({command:'queue.play',queueId:item.id,...source})}><Glyph name="play" size={22}/></button></li>;
    })}
   </ol>:<p>{t("Очередь пуста")}</p>}
   {queue?.startingId&&<p role="status">{t("Запускаем трек…")}</p>}
   {queue?.error&&<p className="remote-error" role="alert">{t(queue.error)}</p>}
  </section>}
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
 const [config,setConfig]=useState<Config>();const [authorized,setAuthorized]=useState(()=>client.hasKey());
 const [state,setState]=useState<RemoteState>();const [connected,setConnected]=useState(false);const [busy,setBusy]=useState(false);
 const [error,setError]=useState('');const [commandError,setCommandError]=useState('');const [notice,setNotice]=useState('');const [selected,setSelected]=useState<PlayerSelection>();const [refresh,setRefresh]=useState(0);
 const [pair,setPair]=useState<Pair>();const [name,setName]=useState(t("Мой Android"));const [pairBusy,setPairBusy]=useState(false);
 const [link]=useState(()=>new URLSearchParams(location.hash.slice(1)));
 const invite=link.get('invite')||'';
 const sharedTrack=link.get('track')||'';
 const initialTrackUrl=/^https:\/\/music\.yandex\.ru\/(?:album\/[0-9]{1,20}\/)?track\/[0-9]{1,20}$/.test(sharedTrack)?sharedTrack:'';
 const revision=useRef(0);const sending=useRef(false);
 useEffect(()=>{if(invite||sharedTrack)history.replaceState(null,'',location.pathname+location.search);},[invite,sharedTrack]);
 async function loadConfig(retry=false){
  try{setConfig(await client.request<Config>('/remote/config'));if(retry)setError('');}
  catch(e){setError((e as Error).message);}
 }
 useEffect(()=>{if(!authorized)void loadConfig();},[authorized]);
 useEffect(()=>{
  if(!authorized)return;
  let active=true;let timer:ReturnType<typeof setTimeout>;let waiting=false;let delay=1000;
  async function poll(){
   if(!active||waiting)return;waiting=true;const version=revision.current;
   try{const next=await client.state();if(active&&version===revision.current){setState(next);setConnected(true);setError('');delay=1000;setSelected(current=>followPlaying(next.media.sessions,current));}}
   catch(e){if(active){setConnected(false);setError((e as Error).message);delay=Math.min(10000,delay*2);if(e instanceof RemoteError&&e.status===401){setAuthorized(false);setState(undefined);}}}
   finally{waiting=false;if(active)timer=setTimeout(poll,document.hidden?10000:delay);}
  }
  const wake=()=>{clearTimeout(timer);if(!waiting)void poll();};
  void poll();window.addEventListener('online',wake);document.addEventListener('visibilitychange',wake);
  return()=>{active=false;clearTimeout(timer);window.removeEventListener('online',wake);document.removeEventListener('visibilitychange',wake);};
 },[authorized,refresh]);
 useEffect(()=>{
  if(!pair)return;let active=true;let timer:ReturnType<typeof setTimeout>;
  async function poll(){try{
   const result=await client.request<{status:string;token?:string}>('/api/pair/poll',{id:pair!.id,secret:pair!.secret});
   if(!active)return;
   if(result.status==='approved'&&result.token){if(!client.remember(result.token))setNotice(t("Браузер запретил сохранение. После закрытия потребуется новый QR."));setAuthorized(true);setPair(undefined);setError('');return;}
   if(result.status==='denied'){setError(t("Подключение отклонено на ПК. Создайте новый QR."));setPair(undefined);return;}
   timer=setTimeout(poll,1500);
  }catch(e){if(active){setError((e as Error).message);if(e instanceof RemoteError&&e.status===400)setPair(undefined);else timer=setTimeout(poll,3000);}}}
  void poll();return()=>{active=false;clearTimeout(timer);};
 },[pair]);
 async function begin(){if(pairBusy)return;setPairBusy(true);setError('');setCommandError('');try{setPair(await client.request<Pair>('/api/pair/start',{invite,name}));}catch(e){setError((e as Error).message);}finally{setPairBusy(false);}}
 async function send(body:object){
  if(sending.current||!connected)return false;sending.current=true;setBusy(true);setError('');setCommandError('');setNotice('');revision.current++;
  try{
   await client.command(body);
   if('command'in body&&body.command==='queue.add')setNotice(t("Трек добавлен в очередь."));
   setRefresh(v=>v+1);return true;
  }catch(e){setCommandError((e as Error).message);if(!(e instanceof RemoteError)||!e.status||e.status===401)setConnected(false);if(e instanceof RemoteError&&e.status===401)setAuthorized(false);setRefresh(v=>v+1);return false;}finally{sending.current=false;setBusy(false);}
 }
 return <div className="remote-shell"><header className="remote-header"><span className="remote-brand"><Glyph name="music" size={22}/>SideWidget</span><span className="remote-connection" role="status">{authorized?(connected?t("Связь с ПК"):t("Нет связи с ПК")):t("Подключение телефона")}</span></header>
  <main className="remote-main">
    {authorized?<RemotePlayer state={state} selected={selected?.id??''} onSelect={id=>setSelected(followPlayer(state?.media.sessions??[],{id,manual:true}))} connected={connected} busy={busy} send={send} initialTrackUrl={initialTrackUrl}/>:<div className="remote-pair"><Glyph name="phone" size={44}/><h1>{pair?t("Подтвердите на ПК"):t("Музыка на ПК. Пульт — здесь.")}</h1>
     {pair?<><p>{t("Сравните код и нажмите «Разрешить» в SideWidget на компьютере.")}</p><strong className="pair-code">{pair.code}</strong><p>{t("Ожидаем подтверждение…")}</p></>:config?.room?<><p>{config.room}</p><label>{t("Имя устройства")}<input autoComplete="off" maxLength={60} placeholder={t("Например, ПК Анны")} value={name===t("Мой Android")?'':name} onChange={e=>setName(e.target.value)}/></label><button className="remote-button" disabled={pairBusy||!name.trim()||name===t("Мой Android")} onClick={()=>void begin()}>{pairBusy?t("Подключаем…"):t("Запросить доступ")}</button></>:invite?<><p>{t("Телефон запомнится после первого подтверждения.")}</p><label>{t("Имя телефона")}<input autoComplete="off" maxLength={60} value={name} onChange={e=>setName(e.target.value)}/></label><button className="remote-button" disabled={pairBusy||!name.trim()} onClick={()=>void begin()}>{pairBusy?t("Подключаем…"):t("Подключить телефон")}</button></>:<><p>{t("Нажмите QR-иконку в карточке музыки SideWidget на ПК. Отсканируйте код или откройте ссылку подключения.")}</p><button onClick={()=>void loadConfig(true)}>{t("Проверить подключение")}</button></>}
    </div>}
    {(commandError||error)&&<p className="remote-error" role="alert">{t(commandError||error)}</p>}{notice&&<p role="status">{notice}</p>}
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
