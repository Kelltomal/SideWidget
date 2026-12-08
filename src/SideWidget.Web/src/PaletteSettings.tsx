import {useEffect,useState} from 'react';
import {t} from './i18n';
import type {Settings,Snapshot} from './types';
import {invoke,nativeAvailable,Notice,useAction} from './ui';

type Colors=Pick<Settings,'accentColor'|'tintColor'>;

export function PaletteSettings({state,disabled,onSaved}:{
 state:Snapshot;disabled:boolean;onSaved:(state:Snapshot)=>void;
}) {
 const {accentColor,tintColor}=state.settings;
 const [draft,setDraft]=useState<Colors>({accentColor,tintColor});
 const {error,busy,run}=useAction();
 useEffect(()=>setDraft({accentColor,tintColor}),[accentColor,tintColor]);
 const light=state.settings.theme==='light'||state.settings.theme==='system'&&document.documentElement.dataset.theme==='light';
 const preset=state.settings.theme;
 const colors=[
  {key:'accentColor',label:'Акцентный цвет',fallback:preset==='ocean'?'#9ee3e6':preset==='violet'?'#e0bee8':light?'#455d74':'#b6c3d0'},
  {key:'tintColor',label:'Оттенок интерфейса',fallback:preset==='ocean'?'#1a4555':preset==='violet'?'#4b365f':light?'#e8f0f9':'#1b253b'},
 ] as const;
 const changed=draft.accentColor!==accentColor||draft.tintColor!==tintColor;
 const locked=disabled||busy;
 function save(next:Colors) {
  void run(async()=>{
   const snapshot=nativeAvailable?await invoke<Snapshot>('settings.colors',next):{...state,settings:{...state.settings,...next}};
   setDraft({accentColor:snapshot.settings.accentColor,tintColor:snapshot.settings.tintColor});
   onSaved(snapshot);
  });
 }
 return <div className="stack">
  <div className="form-row palette-colors">
   {colors.map(({key,label,fallback})=><label key={key}>{t(label)}
    <input type="color" value={draft[key]??fallback} disabled={locked}
     onChange={event=>setDraft({...draft,[key]:event.target.value})}/>
   </label>)}
  </div>
  <div className="row palette-actions">
   <button type="button" className="primary" disabled={locked||!changed} onClick={()=>save(draft)}>{t('Применить цвета')}</button>
   <button type="button" disabled={locked||!accentColor&&!tintColor&&!changed}
    onClick={()=>save({accentColor:null,tintColor:null})}>{t('Сбросить цвета')}</button>
  </div>
  {error&&<Notice error>{error}</Notice>}
 </div>;
}
