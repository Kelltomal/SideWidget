import {useLayoutEffect} from 'react';
import {bridge} from './bridge';
import type {Settings} from './types';

export function useTheme(preference:NonNullable<Settings['theme']>,accent?:string|null,tint?:string|null){
 useLayoutEffect(()=>{
  // First paint uses the saved palette without an entrance transition.
  const frame=requestAnimationFrame(()=>{document.documentElement.dataset.themeReady='true';});
  return()=>cancelAnimationFrame(frame);
 },[]);
 useLayoutEffect(()=>{
  const root=document.documentElement;
  for(const [name,value] of [['accent',accent],['tint',tint]] as const){
   if(value&&/^#[a-f\d]{6}$/i.test(value)){
    root.style.setProperty(`--chosen-${name}`,value);
    root.setAttribute(`data-custom-${name}`,'true');
   }else{
    root.style.removeProperty(`--chosen-${name}`);
    root.removeAttribute(`data-custom-${name}`);
   }
  }
 },[accent,tint]);
 useLayoutEffect(()=>{
  const root=document.documentElement;
  const media=window.matchMedia?.('(prefers-color-scheme: light)');
  function apply(systemLight=media?.matches??false){
   root.dataset.theme=preference==='light'||preference==='system'&&systemLight?'light':'dark';
   root.dataset.palette=preference;
  }
  apply();
  const changed=()=>apply();media?.addEventListener('change',changed);
  const unsubscribe=bridge.subscribe(event=>{if(event.type==='theme.system'&&typeof event.data?.light==='boolean')apply(event.data.light);});
  return()=>{media?.removeEventListener('change',changed);unsubscribe();};
 },[preference]);
}
