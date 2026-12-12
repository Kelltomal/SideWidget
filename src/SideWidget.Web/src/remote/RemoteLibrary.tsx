import {useEffect,useMemo,useRef,useState} from 'react';
import {t} from '../i18n';
import {type Filter,filterHistory,historyDetail,searchLink,trackName} from '../musicLibrary';
import type {RemoteState} from './client';
import {Glyph} from './Glyph';

type Action='play'|'add'|'up'|'down'|'remove';
type Send=(body:object)=>void|Promise<boolean>;

function Tool({icon,label,disabled,click}:{icon:Action;label:string;disabled:boolean;click?:()=>void}) {
 return <button type={click?'button':'submit'} className={'remote-queue-action tool-'+icon} aria-label={label} title={label}
  onClick={click} disabled={disabled}><Glyph name={icon} size={22}/></button>;
}

export function RemoteLibrary({state,disabled,needsChoice,sourceId,send,initialTrackUrl,historyOpen,onHistoryChange}:{
 state:RemoteState;disabled:boolean;needsChoice:boolean;sourceId?:string;send:Send;initialTrackUrl:string;
 historyOpen:boolean;onHistoryChange?:(value:boolean)=>void
}) {
 const section=useRef<HTMLElement>(null);
 const [trackUrl,setTrackUrl]=useState(initialTrackUrl);
 const [query,setQuery]=useState('');
 const [filter,setFilter]=useState<Filter>('all');
 const library=!!state.permissions?.library;
 const history=library&&historyOpen;
 const queue=state.queue;
 const tracks=queue?.tracks??[];
 const entries=state.history?.entries;
 const results=useMemo(()=>filterHistory(entries,filter,query),[entries,filter,query]);
 const time=useMemo(()=>new Intl.DateTimeFormat(document.documentElement.lang||undefined,
  {day:'numeric',month:'short',hour:'2-digit',minute:'2-digit'}),[]);
 const source=sourceId?{id:sourceId}:{};
 const canStart=!disabled&&!needsChoice&&!queue?.startingId;
 const canAdd=!disabled&&!needsChoice;
 useEffect(()=>{if(initialTrackUrl)section.current?.scrollIntoView?.({block:'start'});},[initialTrackUrl]);
 useEffect(()=>{if(!library){setQuery('');setFilter('all');}},[library]);
 function revealTop(){
  if(section.current&&section.current.getBoundingClientRect().top<0)section.current.scrollIntoView?.({block:'start'});
 }
 async function submit(command:'track'|'queue.add'){
  const entered=trackUrl;
  if(!entered.trim()||!(command==='track'?canStart:canAdd))return;
  if(await send({command,trackUrl:entered.trim(),...source}))setTrackUrl(current=>current===entered?'':current);
 }
 return <section id="remote-library" tabIndex={-1} ref={section} className="remote-volume remote-track-queue" aria-label={t("Далее")}>
  <div className="remote-library-head">
  {library?<div role="group" className="remote-library-tabs" aria-label={t("Музыка")}>
   <button type="button" aria-pressed={!history} onClick={()=>{revealTop();onHistoryChange?.(false);}}>{t("Очередь")} <b>{tracks.length}</b></button>
   <button type="button" aria-pressed={history} onClick={()=>{revealTop();onHistoryChange?.(true);}}>{t("История")}</button>
  </div>:<h2>{t("Очередь")} <b>{tracks.length}</b></h2>}
  {history&&<div className="remote-library-search">
   <input type="search" autoComplete="off" placeholder={t("Поиск по истории")} aria-label={t("Поиск по истории")}
    value={query} onChange={event=>{revealTop();setQuery(event.target.value);}}/>
   <select aria-label={t("Показать треки")} value={filter} onChange={event=>{revealTop();setFilter(event.target.value as Filter);}}>
    <option value="all">{t("Все")}</option><option value="sent">{t("Присланные")}</option><option value="played">{t("Играли")}</option>
   </select>
  </div>}
  </div>
  {!history&&<form className="remote-track-form" onSubmit={event=>{event.preventDefault();void submit('track');}}>
   <label>{t("Ссылка на трек Яндекс Музыки")}<input type="url" inputMode="url" autoComplete="off" spellCheck={false} required maxLength={1024}
    placeholder="https://music.yandex.ru/…" value={trackUrl} disabled={disabled} onChange={event=>setTrackUrl(event.target.value)}/></label>
   <Tool icon="play" label={t("Включить сейчас")} disabled={!canStart||!trackUrl.trim()}/>
   <Tool icon="add" label={t("Добавить в очередь")} disabled={!canAdd||!trackUrl.trim()} click={()=>void submit('queue.add')}/>
  </form>}
  {!library&&state.permissions?.library===false&&<p>{t("Для изменения порядка и просмотра истории нужно разрешение владельца ПК.")}</p>}
  {queue?.startingId&&<p role="status">{t("Запускаем трек…")}</p>}
  {queue?.error&&!history&&<p className="remote-error" role="alert">{t(queue.error)}</p>}
  {history?(!results?<p role="status">{t("Загружаем…")}</p>:results.length?
   <ul className="remote-queue-list remote-history-list">{results.map(entry=>{
    const title=trackName(entry);
    return <li key={entry.id}>
     <div className="remote-item"><strong>{title}</strong>{entry.artist&&<span>{entry.artist}</span>}<small>{historyDetail(entry,time)}</small></div>
     <div className="remote-item-tools">
      {entry.url?<><Tool icon="add" label={t("Добавить в очередь")+' — '+title} disabled={!canAdd}
       click={()=>void send({command:'queue.add',trackUrl:entry.url,...source})}/>
       <Tool icon="play" label={t("Включить сейчас: {track}",{track:title})} disabled={!canStart}
        click={()=>void send({command:'track',trackUrl:entry.url,...source})}/></>
       :<a className="remote-queue-action" href={searchLink(entry)} target="_blank" rel="noopener noreferrer"
         title={t("Найти в Яндекс Музыке")} aria-label={t("Найти в Яндекс Музыке")+' — '+title}><Glyph name="search" size={22}/></a>}
     </div>
    </li>;
   })}</ul>:<p>{entries?.length?t("Ничего не найдено. Попробуйте другое имя."):t("История пока пуста")}</p>)
  :tracks.length?<ol className="remote-queue-list" data-edit={library}>
   {tracks.map((item,index)=>{
    const title=trackName(item);
    const locked=disabled||queue?.startingId===item.id;
    const move=(beforeId?:string)=>void send({command:'queue.move',queueId:item.id,...(beforeId?{beforeId}:{})});
    return <li key={item.id} data-failed={queue?.errorId===item.id} data-starting={queue?.startingId===item.id}>
     <div className="remote-item" data-number={index+1}><strong>{title}</strong></div>
     <div className="remote-item-tools">
      {library&&<>
       <Tool icon="up" label={t("Выше: {name}",{name:title})} disabled={locked||!index} click={()=>move(tracks[index-1].id)}/>
       <Tool icon="down" label={t("Ниже: {name}",{name:title})} disabled={locked||index===tracks.length-1} click={()=>move(tracks[index+2]?.id)}/>
      </>}
      <Tool icon="play" label={t("Включить сейчас: {track}",{track:title})} disabled={!canStart}
       click={()=>void send({command:'queue.play',queueId:item.id,...source})}/>
      {library&&<Tool icon="remove" label={t("Убрать из очереди")+' — '+title} disabled={locked}
       click={()=>void send({command:'queue.remove',queueId:item.id})}/>}
     </div>
    </li>;
   })}
  </ol>:<p>{t("Очередь пуста")}</p>}
 </section>;
}
