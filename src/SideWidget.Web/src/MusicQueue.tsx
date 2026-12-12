import {useCallback,useEffect,useMemo,useRef,useState,type DragEvent} from 'react';
import {createPortal} from 'react-dom';
import {t} from './i18n';
import {Icon,invoke,Notice} from './ui';
import './music-queue.css';

import {type Track,type Entry,type Filter,trackName,searchLink,filterHistory,historyDetail} from './musicLibrary';
type State = {
 queue:{tracks:Track[];startingId?:string|null;error?:string|null;errorId?:string|null};
 history?:Entry[]|null;
 historySaveFailed:boolean;
};
const message=(error:unknown)=>error instanceof Error?t(error.message):t("Не удалось выполнить действие. Повторите попытку.");

function Tool({icon,label,disabled=false,action}:{icon:string;label:string;disabled?:boolean;action:()=>void}) {
 return <button type="button" className={'icon-button queue-'+icon} title={label} aria-label={label}
  onClick={action} disabled={disabled}><Icon name={icon==='up'?'chevron':icon} size={17}/></button>;
}

type Summary = {count:number;error?:string|null};
export function MusicQueue({count,error:queueError,onSummary}:Summary&{onSummary:(summary:Summary)=>void}) {
 const dialog=useRef<HTMLDialogElement>(null);
 const language=document.documentElement.lang||undefined;
 const time=useMemo(()=>new Intl.DateTimeFormat(language,{day:'numeric',month:'short',hour:'2-digit',minute:'2-digit'}),[language]);
 const [open,setOpen]=useState(false);
 const [history,setHistory]=useState(false);
 const [filter,setFilter]=useState<Filter>('all');
 const [query,setQuery]=useState('');
 const [link,setLink]=useState('');
 const [state,setState]=useState<State>();
 const [problem,setProblem]=useState('');
 const [readError,setReadError]=useState('');
 const [notice,setNotice]=useState('');
 const [pending,setPending]=useState('');
 const dragging=useRef<string|null>(null);
 const [drop,setDrop]=useState<{id:string;below:boolean}>();
 const revision=useRef(0);
 const writing=useRef(false);
 const accept=useCallback((next:State)=>{
  onSummary({count:next.queue.tracks.length,error:next.queue.error});
  setState(old=>({...next,history:next.history??old?.history}));
  setReadError('');
 },[onSummary]);

 // An old poll must never revert a move, insert or removal. Read history only while visible.
 useEffect(()=>{
  if(!open)return;
  let closed=false;
  let timer:ReturnType<typeof setTimeout>;
  async function poll(){
   const current=revision.current;
   try{
    if(writing.current)return;
    const next=await invoke<State>('music.queue.get',{history});
    if(!closed&&current===revision.current)accept(next);
   }catch(error){if(!closed&&current===revision.current)setReadError(message(error));}
   finally{if(!closed)timer=setTimeout(poll,1200);}
  }
  void poll();
  return ()=>{closed=true;clearTimeout(timer);};
 },[open,history,accept]);

 async function change(action:string,params:object={},fromField=false) {
  if(writing.current)return;
  writing.current=true;revision.current++;
  setPending(action);setProblem('');setNotice('');
  try{
   if(action==='clipboard.readText'){
    const {text}=await invoke<{text:string|null}>(action);
    const url=text?.trim();
    if(!url||url.length>1024||!/^https:\/\/music\.yandex\.ru\/(?:album\/\d{1,20}\/)?track\/\d{1,20}\/?(?:[?#]\S*)?$/i.test(url))
     throw Error(t("Скопируйте ссылку на трек Яндекс Музыки."));
    setLink(url);return;
   }
   if(action==='links.open'){await invoke(action,params);return;}
   const next=await invoke<State>(action,params);
   accept(next);
   if(fromField)setLink('');
   if(action==='music.queue.add')setNotice(t("Трек добавлен в очередь."));
   if(action==='music.queue.now'||action==='music.queue.play')setNotice(t("Трек запущен на ПК."));
  }catch(error){setProblem(message(error));}
  finally{writing.current=false;setPending('');}
 }
 function showHistory(value:boolean){
  setHistory(value);setNotice('');setProblem('');
 }
 const tracks=state?.queue.tracks??[];
 function stopDrag(){
  dragging.current=null;
  setDrop(undefined);
 }
 function placement(event:DragEvent<HTMLLIElement>,index:number){
  const box=event.currentTarget.getBoundingClientRect();
  const below=event.clientY>box.top+box.height/2;
  const beforeId=tracks[index+(below?1:0)]?.id;
  return {below,beforeId};
 }
 const busy=!!pending;
 const launching=!!state?.queue.startingId||pending==='music.queue.play'||pending==='music.queue.now';
 const found=filterHistory(state?.history,filter,query);
 const error=problem||readError||(!history&&state?.queue.error);
 const queueSize=open&&state?tracks.length:count;
 const label=t("Очередь воспроизведения");

 return <>
  <button type="button" className="music-queue-trigger" aria-haspopup="dialog" aria-expanded={open}
   data-failed={!!queueError} aria-label={label+' ('+queueSize+')'+(queueError?' — '+t(queueError):'')} title={queueError?t(queueError):label} onClick={()=>{
    setReadError('');showHistory(false);setOpen(true);dialog.current?.showModal();
   }}>
   <Icon name="queue" size={18}/><span>{t("Очередь")}</span><b data-empty={queueSize===0}>{queueSize}</b>
  </button>
  {createPortal(<dialog className="music-queue" aria-label={label} ref={dialog} onClose={()=>{
   stopDrag();setOpen(false);setQuery('');setFilter('all');setState(undefined);
  }} onClick={event=>{
   if(event.target!==event.currentTarget)return;
   const box=event.currentTarget.getBoundingClientRect();
   if(event.clientX<box.left||event.clientX>box.right||event.clientY<box.top||event.clientY>box.bottom)event.currentTarget.close();
  }}>
   <header>
    <div role="group" aria-label={t("Музыка")}>
     <button type="button" aria-pressed={!history} onClick={()=>showHistory(false)}>{t("Очередь")} <b>{queueSize}</b></button>
     <button type="button" aria-pressed={history} onClick={()=>showHistory(true)}>{t("История")}</button>
    </div>
    <Tool icon="close" label={t("Закрыть")} action={()=>dialog.current?.close()}/>
   </header>
   {open&&(history?<div className="queue-filters">
    <input type="search" value={query} onChange={event=>setQuery(event.target.value)} aria-label={t("Поиск по истории")} placeholder={t("Поиск по истории")}/>
    <select value={filter} onChange={event=>setFilter(event.target.value as Filter)} aria-label={t("Показать треки")}>
     <option value="all">{t("Все")}</option><option value="sent">{t("Присланные")}</option><option value="played">{t("Играли")}</option>
    </select>
   </div>:<form onSubmit={event=>{event.preventDefault();if(link.trim())void change('music.queue.add',{trackUrl:link.trim()},true);}}>
    <div className="queue-link">
     <input aria-label={t("Ссылка на трек Яндекс Музыки")} placeholder={t("Ссылка на трек Яндекс Музыки")}
      value={link} maxLength={1024} disabled={busy} onChange={event=>{setLink(event.target.value);setProblem('');setNotice('');}}/>
     <Tool icon="paste" label={t("Из буфера обмена")} disabled={busy} action={()=>void change('clipboard.readText')}/>
    </div>
    <div className="queue-submit">
     <button type="submit" className="primary" aria-label={t("Добавить в очередь")} disabled={!link.trim()||busy}><Icon name="plus" size={16}/>{t("В очередь")}</button>
     <button type="button" disabled={!link.trim()||busy||launching} onClick={()=>void change('music.queue.now',{trackUrl:link.trim()},true)}>
      <Icon name="play" size={16}/>{t("Включить сейчас")}
     </button>
    </div>
   </form>)}
   {open&&<>
    {error?<Notice error>{error}</Notice>:launching?<Notice>{t("Запускаем трек…")}</Notice>:notice&&<Notice>{notice}</Notice>}
    {state?.historySaveFailed&&<Notice error>{t("Не удалось сохранить историю на этом ПК.")}</Notice>}
    <div className="queue-scroll" key={history?'history':'queue'}>
     {!state||history&&!found?(!readError&&<p role="status">{t("Загружаем…")}</p>):history?
      found?.length?<ul>{found.map(entry=>{
       const name=trackName(entry);
       const details=[entry.artist,entry.title].filter(Boolean).join(' ');
       return <li key={entry.id}>
        <div className="queue-info">
         <strong title={name}>{name}</strong>
         {entry.artist&&<span title={entry.artist}>{entry.artist}</span>}
         <small>{historyDetail(entry,time)}</small>
        </div>
        {entry.url?<div className="queue-tools">
         <Tool icon="plus" label={t("Добавить в очередь")+' — '+name} disabled={busy} action={()=>void change('music.queue.add',{trackUrl:entry.url})}/>
         <Tool icon="play" label={t("Включить сейчас: {track}",{track:name})} disabled={busy||launching} action={()=>void change('music.queue.now',{trackUrl:entry.url})}/>
        </div>:<Tool icon="search" label={t("Найти в Яндекс Музыке")+' — '+details} disabled={busy}
         action={()=>void change('links.open',{url:searchLink(entry)})}/>}
       </li>;
      })}</ul>:<p>{state.history?.length?t("Ничего не найдено. Попробуйте другое имя."):t("История пока пуста")}</p>
      :tracks.length?<ol>{tracks.map((item,index)=>{
       const name=trackName(item);
       const starting=state.queue.startingId===item.id;
       return <li key={item.id} data-failed={state.queue.errorId===item.id} draggable={!busy&&!starting}
        data-insert={drop?.id===item.id?(drop.below?'after':'before'):undefined}
        onDragStart={event=>{
         event.stopPropagation();
         if((event.target as Element).closest('button')){event.preventDefault();return;}
         dragging.current=item.id;
         event.dataTransfer.effectAllowed='move';
         event.dataTransfer.setData('application/x-sidewidget-queue',item.id);
        }}
        onDragOver={event=>{
         if(!dragging.current)return;
         event.preventDefault();event.stopPropagation();event.dataTransfer.dropEffect='move';
         const {below}=placement(event,index);
         if(drop?.id!==item.id||drop.below!==below)setDrop({id:item.id,below});
        }}
        onDrop={event=>{
         event.preventDefault();event.stopPropagation();
         const id=dragging.current;
         const {beforeId}=placement(event,index);
         stopDrag();
         if(id&&item.id!==id&&beforeId!==id)void change('music.queue.move',{id,beforeId});
        }}
        onDragEnd={event=>{event.stopPropagation();stopDrag();}}>
        <small>{index+1}</small>
        <div className="queue-info">
         <strong title={name}>{name}</strong>
         {starting&&<span>{t("Запускаем трек…")}</span>}
        </div>
        <div className="queue-tools">
         <Tool icon="up" label={t("Выше: {name}",{name})} disabled={!index||busy||starting}
          action={()=>void change('music.queue.move',{id:item.id,beforeId:tracks[index-1].id})}/>
         <Tool icon="chevron" label={t("Ниже: {name}",{name})} disabled={index===tracks.length-1||busy||starting}
          action={()=>void change('music.queue.move',{id:item.id,beforeId:tracks[index+2]?.id})}/>
         <Tool icon="play" label={t("Включить сейчас: {track}",{track:name})} disabled={busy||launching}
          action={()=>void change('music.queue.play',{id:item.id})}/>
         <Tool icon="close" label={t("Убрать из очереди")+' — '+name} disabled={busy||starting}
          action={()=>void change('music.queue.remove',{id:item.id})}/>
        </div>
       </li>;
      })}</ol>:<p>{t("Очередь пуста")}</p>}
    </div>
    {history&&!!state?.history?.length&&<footer>
     <button type="button" className="quiet" disabled={busy} onClick={()=>void change('music.history.clear')}>{t("Очистить историю")}</button>
    </footer>}
   </>}
  </dialog>,document.body)}
 </>;
}
