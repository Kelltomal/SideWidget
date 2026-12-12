import {useEffect,useState} from 'react';
import {t} from './i18n';
import type {AudioState,MediaState} from './types';
import {invoke,nativeAvailable,Notice,useAction} from './ui';

export type MusicRoom={id:string;name:string;sourceId:string;outputId:string;volumeLimit:number;dnsName?:string|null};
export type RoomPermissions={playback:boolean;volume:boolean;tracks:boolean;library?:boolean};
type FoundRoom={id:string;room:string;url:string};
const initialPermissions:RoomPermissions={playback:true,volume:true,tracks:false,library:false};

export function RoomApproval({id,busy,decide}:{id:string;busy:boolean;decide:(id:string,approved:boolean,permissions?:RoomPermissions)=>void}){
 const [permissions,setPermissions]=useState(initialPermissions);
 return <>
  <DevicePermissions permissions={permissions} busy={busy} onChange={setPermissions}/>
  <div className="actions"><button type="button" className="primary" disabled={busy||!Object.values(permissions).some(Boolean)} onClick={()=>decide(id,true,permissions)}>{t("Разрешить")}</button><button type="button" disabled={busy} onClick={()=>decide(id,false)}>{t("Отклонить")}</button></div>
 </>;
}

export function DevicePermissions({permissions,busy,onChange}:{permissions:RoomPermissions;busy:boolean;onChange:(value:RoomPermissions)=>void}){
 function option(key:keyof RoomPermissions,label:string){
  return <label className="checkbox"><input type="checkbox" checked={!!permissions[key]} disabled={busy} onChange={event=>{
   const next={...permissions,[key]:event.target.checked};
   if(key==='library'&&next.library)next.tracks=true;
   if(key==='tracks'&&!next.tracks)next.library=false;
   onChange(next);
  }}/>{t(label)}</label>;
 }
 return <>
  {option('playback',"Управление воспроизведением")}
  {option('volume',"Управление громкостью")}
  {option('tracks',"Запуск треков по ссылке")}
  {option('library',"Управление очередью и история ПК")}
 </>;
}

export function HostMusicRoom({room,onSave,busy,nextMusic=false,browsers=[]}:{nextMusic?:boolean;browsers?:string[];room?:MusicRoom|null;onSave:(room:Omit<MusicRoom,'id'>|null)=>void;busy:boolean}){
 const [name,setName]=useState(room?.name??'');
 const [sourceId,setSource]=useState(room?.sourceId??'');
 const [outputId,setOutput]=useState(room?.outputId??'');
 const [percent,setPercent]=useState(room?Math.round(room.volumeLimit*100):70);
 const [dnsName,setDnsName]=useState(room?.dnsName??'');
 const [sessions,setSessions]=useState<MediaState['sessions']>([]);
 const [devices,setDevices]=useState<AudioState['devices']>([]);
 const {run,busy:loading,error}=useAction();
 async function refresh(){
  await run(async()=>{
   const [media,audio]=await Promise.all([invoke<MediaState>('media.get'),invoke<AudioState>('audio.get')]);
   const outputs=audio.devices.filter(device=>device.flow==='output');
   setSessions(media.sessions);setDevices(outputs);
   setSource(previous=>{
    if(previous&&media.sessions.some(s=>s.id===previous))return previous;
    if(previous?.startsWith('browser:'))return previous;
    if(nextMusic&&previous&&/^(?:com\.nextmusic\.client|Next Music(?:\.exe)?|next-music)(?::|$)/i.test(previous))return 'com.nextmusic.client';
    if(previous){
     const app=previous.replace(/:[a-f0-9]{32}$/i,'');
     const matches=media.sessions.filter(s=>s.source===app);
     return matches.length===1?matches[0].id:previous;
    }
    return media.selectedId??media.sessions.find(session=>session.playing)?.id??'';
   });
   setOutput(previous=>previous||outputs.find(device=>device.default)?.id||outputs[0]?.id||'');
  });
 }
 useEffect(()=>{void refresh();},[]);
 const browserTargets=browsers.map(name=>({id:'browser:'+name,name}));
 if(nextMusic)browserTargets.unshift({id:'com.nextmusic.client',name:'Next Music'});
 const selectedSource=sourceId||(browserTargets.length===1?browserTargets[0].id:'');
 const sourceReady=[...sessions,...browserTargets].some(session=>session.id===selectedSource);
 const outputReady=devices.some(device=>device.id===outputId);
 return <fieldset className="phone-remote-content">
  <legend>{t("Общая музыка")}</legend>
  <p>{t("Комнату увидят другие SideWidget в локальной сети. Каждый запрос на управление подтверждается здесь.")}</p>
  <label>{t("Имя комнаты")}<input value={name} maxLength={60} onChange={event=>setName(event.target.value)}/></label>
  <label>{t("Проигрыватель")}<select value={sourceReady?selectedSource:''} onChange={event=>setSource(event.target.value)}><option value="" disabled>{t("Выберите доступный источник")}</option>{browserTargets.map(browser=><option key={browser.id} value={browser.id}>{browser.name} · SideWidget</option>)}{sessions.map(session=><option key={session.id} value={session.id}>{session.title||session.source} · {session.artist||session.source}</option>)}</select></label>
  <label>{t("Устройство вывода")}<select value={outputReady?outputId:''} onChange={event=>setOutput(event.target.value)}><option value="" disabled>{t("Выберите колонку")}</option>{devices.map(device=><option key={device.id} value={device.id}>{device.name}</option>)}</select></label>
  <label>{t("Предел громкости, %")}<input type="number" min="1" max="100" value={percent||''} onChange={event=>setPercent(Number(event.target.value))}/></label>
  <details><summary>{t("Внутреннее DNS-имя")}</summary><div className="phone-remote-content">
   <label>{t("Внутреннее DNS-имя")}<input value={dnsName} maxLength={251} spellCheck={false} onChange={event=>setDnsName(event.target.value)}/></label>
   <small>{t("Оставьте поле пустым, чтобы использовать локальный IP.")}</small>
  </div></details>
  <div className="actions">
   <button type="button" disabled={busy||loading||!name.trim()||!sourceReady||!outputReady||percent<1||percent>100} className="primary" onClick={()=>onSave({name:name.trim(),sourceId:selectedSource,outputId,volumeLimit:percent/100,...dnsName.trim()?{dnsName:dnsName.trim()}: {}})}>{t(room?"Сохранить комнату":"Открыть комнату")}</button>
   <button type="button" disabled={busy||loading} onClick={()=>void refresh()}>{t("Обновить источники и колонки")}</button>
   {room&&<button type="button" disabled={busy} onClick={()=>onSave(null)}>{t("Закрыть комнату")}</button>}
  </div>
  {error&&<Notice error>{error}</Notice>}
 </fieldset>;
}

export function JoinMusicRoom(){
 const {run,busy,error}=useAction();
 const search=useAction();
 const [visible,setVisible]=useState(false);
 const [rooms,setRooms]=useState<FoundRoom[]>();
 const [address,setAddress]=useState(()=>{try{return localStorage.getItem('sidewidget.musicHost')??'';}catch{return '';}});
 async function discover(){await search.run(async()=>setRooms(await invoke<FoundRoom[]>('remote.discovery')));}
 async function open(url:string){await run(async()=>{await invoke('remote.open',{url});
  const host=new URL(url).origin+'/';setAddress(host);
  try{localStorage.setItem('sidewidget.musicHost',host);}catch{}});}
 useEffect(()=>{
  if(!visible)return;
  const timer=setInterval(()=>{if(!search.busy)void discover();},12000);
  return()=>clearInterval(timer);
 },[visible,search.busy]);
 if(!nativeAvailable)return null;
 return <details className="phone-remote-settings" onToggle={event=>{setVisible(event.currentTarget.open);if(event.currentTarget.open&&!search.busy)void discover();}}>
  <summary>{t("Музыка на другом ПК")}</summary>
  <div className="phone-remote-content">
   <div className="actions"><button type="button" disabled={search.busy} onClick={()=>void discover()}>{t("Найти комнаты")}</button></div>
   {search.busy&&!rooms?<p role="status">{t("Ищем комнаты в локальной сети…")}</p>:rooms?.length===0?<p role="status">{t("Комнаты не найдены. Проверьте сеть или введите адрес с ПК-хоста.")}</p>:null}
   {!!rooms?.length&&<ul className="room-list">{rooms.map(room=><li className="remote-device" key={room.id}><div><strong>{room.room}</strong><small>{room.url}</small></div><button type="button" disabled={busy} onClick={()=>void open(room.url)}>{t("Открыть пульт")}</button></li>)}</ul>}
   <form className="phone-remote-content" onSubmit={event=>{event.preventDefault();void open(address.trim());}}>
    <label>{t("HTTP-адрес пульта")}<input type="url" spellCheck={false} autoComplete="off" placeholder="http://192.168.1.10:47831/" value={address} onChange={event=>setAddress(event.target.value)}/></label>
    <div className="actions"><button type="submit" disabled={busy||!address.trim()}>{t("Открыть по адресу")}</button></div>
   </form>
   {(error||search.error)&&<Notice error>{error||search.error}</Notice>}
  </div>
 </details>;
}
