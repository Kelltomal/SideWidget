import {useEffect,useState} from 'react';
import {invoke,nativeAvailable} from './ui';
import type {TrackHistory} from './types';

const width=720;
const middle=12;
const emptyLevels:readonly number[]=[];

export function SessionWaveform({id,title,artist,duration,expanded,progress}:{
 id:string;title:string;artist:string;duration:number;expanded:boolean;progress:number;
}) {
 const [levels,setLevels]=useState<readonly number[]>(emptyLevels);
 useEffect(()=>{
  if(!expanded||!nativeAvailable)return;
  let active=true;
  let timer:ReturnType<typeof setTimeout>;
  async function read(){
   try {
    const history=await invoke<TrackHistory>('media.waveform',{id});
    if(active)setLevels(history?.title===title&&history.artist===artist&&history.durationSeconds===duration
     ?history.levels:emptyLevels);
   }catch{if(active)setLevels(emptyLevels);}
   finally{if(active)timer=setTimeout(read,120);}
  }
  void read();
  return()=>{active=false;clearTimeout(timer);};
 },[id,title,artist,duration,expanded]);
 return <TrackWaveform levels={levels} progress={progress}/>;
}

export function TrackWaveform({levels,progress}:{levels:readonly number[];progress:number}) {
 const cursor=Math.max(0,Math.min(1,progress))*width;
 const step=width/levels.length;
 const stroke=[];
 for(let bin=0;bin<levels.length&&bin*step<=cursor;bin++){
  const height=Math.min(1,levels[bin])*9;
  if(!Number.isFinite(height)||height<.4)continue;
  stroke.push(`M${bin*step} ${(middle-height).toFixed(2)}V${(middle+height).toFixed(2)}`);
 }
 return <svg className="track-waveform" viewBox={`0 0 ${width} 24`} preserveAspectRatio="none" aria-hidden="true">
  <path className="track-waveform-baseline" d={cursor>0?`M0 ${middle} H${cursor}`:''} vectorEffect="non-scaling-stroke"/>
  <path className="track-waveform-history" d={stroke.join('')} vectorEffect="non-scaling-stroke"/>
 </svg>;
}
