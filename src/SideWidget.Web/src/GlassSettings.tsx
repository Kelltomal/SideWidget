import {useEffect,useRef} from 'react';
import {t} from './i18n';
import {SettingsSlider} from './SettingsSlider';
import type {Settings,Snapshot} from './types';
import {invoke,nativeAvailable,Notice,useAction} from './ui';

export const defaultGlass={transparency:87,blur:17,refraction:0,dispersion:0,gloss:0,distortImage:true,fishEye:14,textOutline:true};
type GlassChange=Partial<NonNullable<Settings['glass']>> & {enabled?:boolean};

export function applyGlassStyles(glass:typeof defaultGlass) {
 document.documentElement.dataset.textOutline=String(glass.textOutline);
 const style=document.documentElement.style;
 style.setProperty('--glass-transparency',String(glass.transparency));
 style.setProperty('--glass-refraction',String(glass.distortImage?0:glass.refraction/100));
 style.setProperty('--glass-gloss',String(glass.gloss/100));
}

const glassRanges=[
 {key:'transparency',label:'Прозрачность фона',min:0,max:100},
 {key:'blur',label:'Размытие фона',min:0,max:100},
 {key:'refraction',label:'Блик на кромке',min:0,max:100},
 {key:'fishEye',label:'Рыбий глаз',min:0,max:100},
 {key:'dispersion',label:'Дисперсия изображения',min:0,max:100},
 {key:'gloss',label:'Глянец',min:0,max:100},
] as const;

export function GlassSettings({state,disabled,blurAvailable,opticalAvailable,onSaved}:{
 state:Snapshot;disabled:boolean;blurAvailable:boolean;opticalAvailable:boolean;onSaved:(state:Snapshot)=>void;
}) {
 const {error,busy,run}=useAction();
 const enabled=state.settings.glassEnabled??true;
 const current={...defaultGlass,...state.settings.glass};
 const saved=useRef(current);
 saved.current=current;
 const pending=useRef<GlassChange|null>(null);
 const timer=useRef<ReturnType<typeof setTimeout>|undefined>(undefined);
 const previewing=useRef(false);
 const clearQueue=()=>{
  clearTimeout(timer.current);
  timer.current=undefined;
  pending.current=null;
 };
 useEffect(()=>()=>{
  clearQueue();
  if(previewing.current){
   applyGlassStyles(saved.current);
   if(nativeAvailable)void invoke('settings.glass.preview').catch(()=>{});
  }
 },[]);
 function preview(change:GlassChange|null) {
  applyGlassStyles({...current,...change});
  if(change===null){
   clearQueue();
   if(previewing.current&&nativeAvailable)void invoke('settings.glass.preview').catch(()=>{});
   previewing.current=false;
   return;
  }
  previewing.current=true;
  if(!nativeAvailable)return;
  pending.current=change;
  if(timer.current!==undefined)return;
  timer.current=setTimeout(()=>{
   const next=pending.current;
   clearQueue();
   if(next)void invoke('settings.glass.preview',next).catch(()=>{});
  },55);
 }
 function save(change:GlassChange) {
  clearQueue();
  return run(async()=>{
   const {enabled:nextEnabled,...appearance}=change;
   const next=nativeAvailable?await invoke<Snapshot>('settings.glass',change):{
    ...state,settings:{...state.settings,glassEnabled:nextEnabled??enabled,glass:{...current,...appearance}},
   };
   previewing.current=false;
   applyGlassStyles({...defaultGlass,...next.settings.glass});
   onSaved(next);
   return true;
  });
 }
 return <div className="stack">
  <label className="checkbox"><input type="checkbox" checked={enabled} disabled={disabled||busy}
   onChange={event=>void save({enabled:event.target.checked})}/>{t('Эффект стекла')}</label>
  <label className="checkbox"><input type="checkbox" checked={current.textOutline} disabled={disabled||busy||!enabled}
   onChange={event=>void save({textOutline:event.target.checked})}/>{t('Обводка текста')}</label>
  <label className="checkbox"><input type="checkbox" checked={current.distortImage} disabled={disabled||busy||!enabled}
   onChange={event=>void save({distortImage:event.target.checked})}/>{t('Искажать изображение за панелью')}</label>
  {current.distortImage&&!opticalAvailable&&<small>{t('Искажение изображения недоступно.')}</small>}
  <div className="glass-controls-grid">{glassRanges.map(range=>{
   const label=current.distortImage&&range.key==='refraction'?'Преломление изображения':range.label;
   const imageOptics=range.key==='fishEye'||range.key==='dispersion'||current.distortImage&&range.key==='refraction';
   return <SettingsSlider key={range.key} range={{...range,label}} saved={current[range.key]} unit="%"
    disabled={disabled||busy||!enabled||(range.key==='blur'&&!blurAvailable)||(imageOptics&&(!current.distortImage||!opticalAvailable))}
    onPreview={value=>preview(value===null?null:{[range.key]:value})} save={value=>save({[range.key]:value})}/>;
  })}</div>
  {error&&<Notice error>{error}</Notice>}
 </div>;
}
