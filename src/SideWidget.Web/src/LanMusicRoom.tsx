import {useEffect,useState} from 'react';
import {t} from './i18n';
import type {AudioState,MediaState} from './types';
import {invoke,nativeAvailable,Notice,useAction} from './ui';

export type MusicRoom={id:string;name:string;sourceId:string;outputId:string;volumeLimit:number;dnsName?:string|null;certificateThumbprint?:string|null};
export type RoomPermissions={playback:boolean;volume:boolean;tracks:boolean};
type FoundRoom={id:string;room:string;url:string};
const initialPermissions={playback:true,volume:true,tracks:false};

export function RoomApproval({id,busy,decide}:{id:string;busy:boolean;decide:(id:string,approved:boolean,permissions?:RoomPermissions)=>void}){
 const [permissions,setPermissions]=useState(initialPermissions);
 function option(key:keyof RoomPermissions,label:string){
  return <label className="checkbox"><input type="checkbox" checked={permissions[key]} onChange={event=>setPermissions({...permissions,[key]:event.target.checked})}/>{t(label)}</label>;
 }
 return <>
  {option('playback',"Управление воспроизведением")}
  {option('volume',"Управление громкостью")}
  {option('tracks',"Запуск треков по ссылке")}
  <div className="actions"><button type="button" className="primary" disabled={busy||!Object.values(permissions).some(Boolean)} onClick={()=>decide(id,true,permissions)}>{t("Разрешить")}</button><button type="button" disabled={busy} onClick={()=>decide(id,false)}>{t("Отклонить")}</button></div>
 </>;
}

export function HostMusicRoom({room,onSave,busy}:{room?:MusicRoom|null;onSave:(room:Omit<MusicRoom,'id'>|null)=>void;busy:boolean}){
 const [name,setName]=useState(room?.name??'');
 const [sourceId,setSource]=useState(room?.sourceId??'');
 const [outputId,setOutput]=useState(room?.outputId??'');
 const [percent,setPercent]=useState(room?Math.round(room.volumeLimit*100):70);
 const [dnsName,setDnsName]=useState(room?.dnsName??'');
 const [thumbprint,setThumbprint]=useState(room?.certificateThumbprint??'');
 const [sessions,setSessions]=useState<MediaState['sessions']>([]);
 const [devices,setDevices]=useState<AudioState['devices']>([]);
 const {run,busy:loading,error}=useAction();
 async function refresh(){
  await run(async()=>{
   const [media,audio]=await Promise.all([invoke<MediaState>('media.get'),invoke<AudioState>('audio.get')]);
   const outputs=audio.devices.filter(device=>device.flow==='output');
   setSessions(media.sessions);setDevices(outputs);
   setSource(previous=>previous||media.sessions.find(session=>session.playing)?.id||media.sessions[0]?.id||'');
   setOutput(previous=>previous||outputs.find(device=>device.default)?.id||outputs[0]?.id||'');
  });
 }
 useEffect(()=>{void refresh();},[]);
 const sourceReady=sessions.some(session=>session.id===sourceId);
 const outputReady=devices.some(device=>device.id===outputId);
 return <fieldset className="phone-remote-content">
  <legend>{t("Общая музыка")}</legend>
  <p>{t("Комнату увидят другие SideWidget в локальной сети. Каждый запрос на управление подтверждается здесь.")}</p>
  <label>{t("Имя комнаты")}<input value={name} maxLength={60} onChange={event=>setName(event.target.value)}/></label>
  <label>{t("Проигрыватель")}<select value={sourceReady?sourceId:''} onChange={event=>setSource(event.target.value)}><option value="" disabled>{t("Выберите доступный источник")}</option>{sessions.map(session=><option key={session.id} value={session.id}>{session.title||session.source} · {session.artist||session.source}</option>)}</select></label>
  <label>{t("Устройство вывода")}<select value={outputReady?outputId:''} onChange={event=>setOutput(event.target.value)}><option value="" disabled>{t("Выберите колонку")}</option>{devices.map(device=><option key={device.id} value={device.id}>{device.name}</option>)}</select></label>
  <label>{t("Предел громкости, %")}<input type="number" min="1" max="100" value={percent||''} onChange={event=>setPercent(Number(event.target.value))}/></label>
  <details><summary>{t("Корпоративный HTTPS")}</summary><div className="phone-remote-content">
   <label>{t("Внутреннее DNS-имя")}<input value={dnsName} maxLength={251} spellCheck={false} onChange={event=>setDnsName(event.target.value)}/></label>
   <label>{t("Отпечаток сертификата Windows")}<input value={thumbprint} maxLength={64} spellCheck={false} onChange={event=>setThumbprint(event.target.value)}/></label>
   <small>{t("Оставьте оба поля пустыми, чтобы использовать сертификат SideWidget и локальный IP.")}</small>
  </div></details>
  <div className="actions">
   <button type="button" disabled={busy||loading||!name.trim()||!sourceReady||!outputReady||percent<1||percent>100||Boolean(dnsName.trim())!==Boolean(thumbprint.trim())} className="primary" onClick={()=>onSave({name:name.trim(),sourceId,outputId,volumeLimit:percent/100,...dnsName.trim()?{dnsName:dnsName.trim(),certificateThumbprint:thumbprint.trim()}: {}})}>{t(room?"Сохранить комнату":"Открыть комнату")}</button>
   <button type="button" disabled={busy||loading} onClick={()=>void refresh()}>{t("Обновить источники и колонки")}</button>
   {room&&<button type="button" disabled={busy} onClick={()=>onSave(null)}>{t("Закрыть комнату")}</button>}
  </div>
  {error&&<Notice error>{error}</Notice>}
 </fieldset>;
}

export function JoinMusicRoom(){
 const {run,busy,error}=useAction();
 const [visible,setVisible]=useState(false);
 const [rooms,setRooms]=useState<FoundRoom[]>();
 const [address,setAddress]=useState('');
 async function discover(){await run(async()=>setRooms(await invoke<FoundRoom[]>('remote.discovery')));}
 async function open(url:string){await run(async()=>{await invoke('remote.open',{url});});}
 useEffect(()=>{
  if(!visible)return;
  const timer=setInterval(()=>{if(!busy)void discover();},12000);
  return()=>clearInterval(timer);
 },[visible,busy]);
 if(!nativeAvailable)return null;
 return <details className="phone-remote-settings" onToggle={event=>{setVisible(event.currentTarget.open);if(event.currentTarget.open&&!busy)void discover();}}>
  <summary>{t("Музыка на другом ПК")}</summary>
  <div className="phone-remote-content">
   <div className="actions"><button type="button" disabled={busy} onClick={()=>void discover()}>{t("Найти комнаты")}</button></div>
   {busy&&!rooms?<p role="status">{t("Ищем комнаты в локальной сети…")}</p>:rooms?.length===0?<p role="status">{t("Комнаты не найдены. Проверьте сеть или введите адрес с ПК-хоста.")}</p>:null}
   {!!rooms?.length&&<ul className="room-list">{rooms.map(room=><li className="remote-device" key={room.id}><div><strong>{room.room}</strong><small>{room.url}</small></div><button type="button" disabled={busy} onClick={()=>void open(room.url)}>{t("Открыть пульт")}</button></li>)}</ul>}
   <form className="phone-remote-content" onSubmit={event=>{event.preventDefault();void open(address.trim());}}>
    <label>{t("HTTPS-адрес пульта")}<input type="url" spellCheck={false} autoComplete="off" placeholder="https://192.168.1.10:47831/" value={address} onChange={event=>setAddress(event.target.value)}/></label>
    <div className="actions"><button type="submit" disabled={busy||!address.trim()}>{t("Открыть по адресу")}</button></div>
   </form>
   {error&&<Notice error>{error}</Notice>}
  </div>
 </details>;
}
