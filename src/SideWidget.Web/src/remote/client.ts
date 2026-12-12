import {t} from '../i18n';
import type {MediaState} from '../types';
import type {Entry,Track} from '../musicLibrary';
import type {RoomPermissions} from '../LanMusicRoom';

export type RemoteHistory={version:string;entries:Entry[]};

export type RemoteState={media:MediaState;canOpenTrack?:boolean;permissions?:RoomPermissions;history?:RemoteHistory;audio:{sources?:Record<string,{volume:number;muted:boolean}>;volumeLimit?:number|null};queue?:{tracks:Track[];errorId?:string|null;startingId?:string|null;error?:string|null}};
export class RemoteError extends Error {constructor(message:string,public status=0){super(message);}}
export class RemoteClient {
 private artwork=new Map<string,string>();
 private key='';
 constructor(){this.reloadKey();}
 reloadKey(){try{this.key=localStorage.getItem('sidewidget.remote.key')||'';}catch{this.key='';}}
 hasKey(){return !!this.key;}
 remember(key:string){this.key=key;try{localStorage.setItem('sidewidget.remote.key',key);localStorage.removeItem('sidewidget.remote.revoked');return true;}catch{return false;}}
 forget(){
  const previous=this.key;
  this.key='';
  try{
   if(previous&&localStorage.getItem('sidewidget.remote.key')===previous){
    localStorage.removeItem('sidewidget.remote.key');
    localStorage.setItem('sidewidget.remote.revoked','1');
   }
  }catch{}
 }
 async request<T>(path:string,body?:object,historyVersion?:string):Promise<T>{
  const key=this.key;
  const abort=new AbortController();const timer=setTimeout(()=>abort.abort(),body&&('trackUrl'in body||'queueId'in body)?50000:10000);
  try{
   const response=await fetch(path,{method:body?'POST':'GET',headers:{'X-SideWidget-Key':key,...path==='/api/state'?{'X-SideWidget-Artwork':[...this.artwork.keys()].join(',')}:{},...historyVersion?{'X-SideWidget-History':historyVersion}:{},...body?{'Content-Type':'application/json'}:{}},body:body?JSON.stringify(body):undefined,signal:abort.signal,cache:'no-store',credentials:'omit',redirect:'error'});
   if(response.status===401){if(key===this.key)this.forget();throw new RemoteError(t("Доступ отозван. Подключите телефон заново через QR на ПК."),401);}
   if(!response.ok){const data=await response.json().catch(()=>({}));throw new RemoteError(t(typeof data.message==='string'&&data.message?data.message:"ПК не выполнил запрос. Обновите состояние и повторите вручную."),response.status);}
   return await response.json() as T;
  }catch(error){
   if(error instanceof RemoteError)throw error;
   throw new RemoteError(path==='/api/command'?t("Нет ответа ПК. Проверьте результат перед повтором команды."):t("Нет связи с ПК. Проверяем подключение…"));
  }finally{clearTimeout(timer);}
 }
 async state(history?:RemoteHistory|true){
  const known=history===true?undefined:history;
  const state=await this.request<RemoteState>('/api/state',undefined,history?known?.version??'*':undefined);
  if(!history||!state.permissions?.library||!state.permissions.tracks)delete state.history;
  else if(state.history&&!Array.isArray(state.history.entries)){
   state.history=known?.version===state.history.version?known:undefined;
  }
  for(const session of state.media.sessions){
   if(session.artworkKey){if(session.artwork){this.artwork.set(session.artworkKey,session.artwork);while(this.artwork.size>16)this.artwork.delete(this.artwork.keys().next().value!);}else session.artwork=this.artwork.get(session.artworkKey);}
  }
  return state;
 }
 command(body:object){
  const bytes=crypto.getRandomValues(new Uint8Array(16));
  bytes[6]=(bytes[6]&0x0f)|0x40;
  bytes[8]=(bytes[8]&0x3f)|0x80;
  const hex=Array.from(bytes,byte=>byte.toString(16).padStart(2,'0')).join('');
  const requestId=[hex.slice(0,8),hex.slice(8,12),hex.slice(12,16),hex.slice(16,20),hex.slice(20)].join('-');
  return this.request('/api/command',{...body,requestId});
 }
}
