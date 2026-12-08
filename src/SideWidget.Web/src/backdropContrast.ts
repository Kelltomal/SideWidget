import {useEffect} from 'react';
import {bridge} from './bridge';
import {nativeAvailable} from './ui';

type MapSample={active:boolean;rgba?:string;levels?:string;columns:number;rows:number;left:number;width:number;height:number;header:number};
type Color=readonly [number,number,number,number];
const transparent:Color=[0,0,0,0];
const labels='h1,h2,h3,p,label,small,output,span,strong,button,input,textarea,select,.search-field';
const independentInk='dialog,.action-menu,.audio-mixer-menu,[role=alert],.error,.primary,[aria-pressed=true],[aria-selected=true]';

function inkRects(element:HTMLElement,textMeasure:CanvasRenderingContext2D|null) {
 const text=Array.from(element.childNodes).filter(node=>node.nodeType===Node.TEXT_NODE&&node.textContent?.trim());
 if(text.length){
  const range=document.createRange();
  return text.flatMap(node=>{range.selectNodeContents(node);return Array.from(range.getClientRects());});
 }
 if(element.matches('.search-field')){
  const icon=element.querySelector('svg');
  if(icon)return [icon.getBoundingClientRect()];
 }
 if(element instanceof HTMLInputElement&&textMeasure){
  const rect=element.getBoundingClientRect(),style=getComputedStyle(element);
  textMeasure.font=`${style.fontWeight} ${style.fontSize} ${style.fontFamily}`;
  const start=Number.parseFloat(style.paddingLeft)||0,end=Number.parseFloat(style.paddingRight)||0;
  const width=Math.min(rect.width-start-end,textMeasure.measureText(element.value||element.placeholder).width);
  if(width>0){
   const x=style.direction==='rtl'?rect.right-end-width:rect.left+start;
   return [new DOMRect(x,rect.top,width,rect.height)];
  }
 }
 return element.matches('button,input,select,textarea,.search-field')?[element.getBoundingClientRect()]:[];
}

function backgroundColor(value:string):Color {
 const normalized=value.startsWith('color(srgb ');
 if(!normalized&&!value.startsWith('rgb'))return transparent;
 const parts=value.match(/-?\d*\.?\d+%?/g);
 if(!parts||parts.length<3)return transparent;
 const number=(part:string,max:number)=>Math.min(max,Math.max(0,Number.parseFloat(part)*(part.endsWith('%')?max/100:1)));
 const channel=(part:string)=>number(part,normalized?1:255)*(normalized?255:1);
 return [channel(parts[0]),channel(parts[1]),channel(parts[2]),parts[3]?number(parts[3],1):1];
}

function composite(front:Color,back:Color):Color {
 if(front[3]===0)return back;
 const remainder=back[3]*(1-front[3]),alpha=front[3]+remainder;
 return [(front[0]*front[3]+back[0]*remainder)/alpha,(front[1]*front[3]+back[1]*remainder)/alpha,
  (front[2]*front[3]+back[2]*remainder)/alpha,alpha];
}

function luminance(color:Color) {
 const linear=(value:number)=>{const channel=value/255;return channel<=.04045?channel/12.92:((channel+.055)/1.055)**2.4;};
 return .2126*linear(color[0])+.7152*linear(color[1])+.0722*linear(color[2]);
}

export function useBackdropInk(expanded:boolean) {
 useEffect(()=>{
  if(!nativeAvailable||!expanded)return;
  const systemContrast=window.matchMedia?.('(forced-colors: active)');
  let textMeasure:CanvasRenderingContext2D|null|undefined;
  const painted=new Set<HTMLElement>();
  let pending=new WeakMap<HTMLElement,string>();
  function clear(){
   for(const node of painted)delete node.dataset.backdropInk;
   painted.clear();
   pending=new WeakMap();
  }
  const unsubscribe=bridge.subscribe(event=>{
   if(event.type!=='shell.contrast')return;
   const sample=event.data as MapSample;
   if(!sample?.active||systemContrast?.matches){clear();return;}
   if(!sample.columns||!sample.rows||sample.width<=0||sample.height<=0)return;
   const packed=atob(sample.rgba??sample.levels??'');
   const count=sample.columns*sample.rows;
   if(packed.length!==count*(sample.rgba?4:1))return;
   if(textMeasure===undefined)textMeasure=document.createElement('canvas').getContext('2d');
   const app=document.querySelector<HTMLElement>('.app');
   const main=app?.querySelector('main')?.getBoundingClientRect();
   if(!app)return;
   const visible=new Set<HTMLElement>();
   const surfaces=new Map<HTMLElement,Color>();
   const themeInk=document.documentElement.dataset.theme==='light'?'dark':'light';
   const surface=(node:HTMLElement):Color=>{
    const cached=surfaces.get(node);
    if(cached)return cached;
    const background=backgroundColor(getComputedStyle(node).backgroundColor);
    const parent=node===app?null:node.parentElement;
    const combined=background[3]===1||!parent?background:composite(background,surface(parent));
    surfaces.set(node,combined);
    return combined;
   };
   const backgrounds=sample.rgba?Array.from({length:count},(_,index):Color=>{
    const i=index*4;
    return [packed.charCodeAt(i),packed.charCodeAt(i+1),packed.charCodeAt(i+2),packed.charCodeAt(i+3)/255];
   }):undefined;
   for(const node of Array.from(app.querySelectorAll<HTMLElement>(labels))){
    if(node.closest(independentInk)||node.matches('input:is([type=color],[type=range],[type=checkbox],[type=radio])'))continue;
    const inMain=main&&node.closest('main');
    const minY=inMain?main.top:0;
    const maxY=Math.min(inMain?main.bottom:innerHeight,sample.height-sample.header);
    const cells=new Set<number>();
    for(const rect of inkRects(node,textMeasure)){
     const top=Math.max(rect.top,minY),bottom=Math.min(rect.bottom,maxY);
     const left=Math.max(rect.left,sample.left),right=Math.min(rect.right,sample.left+sample.width);
     if(right<=left||bottom<=top)continue;
     const columnAt=(x:number)=>Math.min(sample.columns-1,Math.floor((x-sample.left)*sample.columns/sample.width));
     const rowAt=(y:number)=>Math.min(sample.rows-1,Math.floor((y+sample.header)*sample.rows/sample.height));
     for(let row=rowAt(top);row<=rowAt(bottom);row++)
      for(let column=columnAt(left);column<=columnAt(right);column++)cells.add(row*sample.columns+column);
    }
    const overlay=backgrounds&&cells.size?surface(node):transparent;
    const measured=Array.from(cells).flatMap(index=>{
     if(!backgrounds)return [packed.charCodeAt(index)/255];
     const background=backgrounds[index];
     return background[3]||overlay[3]>.95?[luminance(composite(overlay,background))]:[];
    }).sort((a,b)=>a-b);
    if(!measured.length){pending.delete(node);continue;}
    const current=node.dataset.backdropInk??themeInk;
    const darker=measured[Math.floor((measured.length-1)*.2)];
    const ink=darker>=(current==='dark'?.18:.23)?'dark':'light';
    visible.add(node);
    if(current!==ink&&pending.get(node)!==ink){
     pending.set(node,ink);
     continue;
    }
    pending.delete(node);
    if(node.dataset.backdropInk!==ink)node.dataset.backdropInk=ink;
   }
   for(const node of painted)if(!visible.has(node)){delete node.dataset.backdropInk;pending.delete(node);}
   painted.clear();
   for(const node of visible)painted.add(node);
  });
  systemContrast?.addEventListener('change',clear);
  return()=>{unsubscribe();systemContrast?.removeEventListener('change',clear);clear();};
 },[expanded]);
}
