import {useEffect,useEffectEvent,useRef,useState,type CSSProperties} from 'react';
import {t} from './i18n';

export function SettingsSlider({range,saved,disabled,save,onPreview,unit=""}:{
 range:{label:string;min:number;max:number};saved:number;disabled:boolean;save:(value:number)=>Promise<unknown>;
 onPreview?:(value:number|null)=>void;unit?:string;
}) {
 const [value,setValue]=useState(saved);
 const input=useRef<HTMLInputElement>(null);
 const draft=useRef(saved);
 const pointer=useRef<number|null>(null);
 const pending=useRef(false);
 const wheelTimer=useRef<ReturnType<typeof setTimeout>|undefined>(undefined);
 function change(next:number) {
  draft.current=next;
  setValue(next);
 }
 function stopWheel() {
  clearTimeout(wheelTimer.current);
  wheelTimer.current=undefined;
 }
 useEffect(()=>{
  if(pointer.current===null&&wheelTimer.current===undefined)change(saved);
 },[saved]);
 async function commit(next:number) {
  stopWheel();
  if(pending.current||disabled)return;
  if(next===saved){onPreview?.(null);return;}
  pending.current=true;
  try {
   if(!await save(next)){change(saved);onPreview?.(null);}
  } finally {
   pending.current=false;
  }
 }
 const adjustWithWheel=useEffectEvent((event:WheelEvent)=>{
  if(disabled||pending.current||pointer.current!==null||event.ctrlKey||
   !event.deltaY||Math.abs(event.deltaX)>Math.abs(event.deltaY))return;
  event.preventDefault();
  const next=Math.max(range.min,Math.min(range.max,draft.current-Math.sign(event.deltaY)));
  if(next===draft.current)return;
  change(next);
  onPreview?.(next);
  stopWheel();
  wheelTimer.current=setTimeout(()=>void commit(draft.current),160);
 });
 useEffect(()=>{
  const element=input.current;
  const onWheel=(event:WheelEvent)=>adjustWithWheel(event);
  element?.addEventListener('wheel',onWheel,{passive:false});
  return()=>{
   element?.removeEventListener('wheel',onWheel);
   stopWheel();
  };
 },[]);
 const fill=(value-range.min)/(range.max-range.min)*100;
 return <label className="slider-label settings-range">
  <span>{t(range.label)}<span aria-hidden="true">{value}{unit}</span></span>
  <input ref={input} type="range" min={range.min} max={range.max} value={value} disabled={disabled}
   style={{'--range-progress':`${fill}%`} as CSSProperties}
   aria-label={t(range.label)} aria-valuetext={unit?`${value}${unit}`:undefined} onChange={event=>{
    const next=event.target.valueAsNumber;
    change(next);
    // Assistive technology can change a range without a pointer or key event.
    if(pointer.current===null&&document.activeElement!==event.currentTarget)void commit(next);
    else onPreview?.(next);
   }}
   onPointerDown={event=>{
    if(event.button!==0||!event.isPrimary)return;
    stopWheel();
    pointer.current=event.pointerId;
    event.currentTarget.setPointerCapture?.(event.pointerId);
   }}
   onPointerUp={event=>{
    if(pointer.current!==event.pointerId)return;
    pointer.current=null;
    void commit(event.currentTarget.valueAsNumber);
   }}
   onLostPointerCapture={event=>{
    if(pointer.current!==event.pointerId)return;
    pointer.current=null;
    void commit(draft.current);
   }}
   onPointerCancel={event=>{
    if(pointer.current!==event.pointerId)return;
    pointer.current=null;
    if(onPreview){change(saved);onPreview(null);}
    else void commit(event.currentTarget.valueAsNumber);
   }}
   onKeyUp={event=>void commit(event.currentTarget.valueAsNumber)}
   onBlur={()=>{
    if(pointer.current===null&&wheelTimer.current===undefined)void commit(draft.current);
   }}/>
 </label>;
}
