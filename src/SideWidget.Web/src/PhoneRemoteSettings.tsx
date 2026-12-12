import {t,locale} from './i18n';
import {useEffect,useId,useRef,useState} from 'react';
import QRCode from 'qrcode';
import {CopyButton,Icon,invoke,nativeAvailable,Notice,useAction} from './ui';
import {DevicePermissions,HostMusicRoom,JoinMusicRoom,RoomApproval,type MusicRoom,type RoomPermissions} from './LanMusicRoom';
import './phone-remote-settings.css';

type RemoteInfo={nextMusic?:{available:boolean;installed:boolean};browsers?:string[];enabled:boolean;running:boolean;adapterId?:string;port:number;adapters:{id:string;name:string;address:string}[];url?:string;room?:MusicRoom|null;discoveryError?:string;message?:string;startup:{enabled:boolean;message?:string};access:{inviteExpires?:string|null;devices:{id:string;name:string;lastSeen:string;permissions?:RoomPermissions|null}[];pending:{id:string;name:string;code:string}[]}};
type Invitation={url:string;expires:string};

export function MusicRemoteButton(){
 const dialog=useRef<HTMLDialogElement>(null);
 const [open,setOpen]=useState(false);
 const title=useId();
 const label=t("Подключения по QR-коду");
 if(!nativeAvailable)return null;
 return <>
  <button type="button" className="icon-button" aria-label={label} title={label} aria-haspopup="dialog" aria-expanded={open} onClick={()=>{
   dialog.current?.showModal();
   setOpen(true);
  }}><Icon name="qr"/></button>
  <dialog ref={dialog} className="music-remote-dialog" aria-labelledby={title} onClose={()=>setOpen(false)}>
   <div className="section-heading">
    <h2 id={title}>{t("Подключения в локальной сети")}</h2>
    <button type="button" className="icon-button" aria-label={t("Закрыть")} onClick={()=>dialog.current?.close()}><Icon name="close"/></button>
   </div>
   {open&&<PhoneRemoteControls active quick/>}
  </dialog>
 </>;
}

export function PhoneRemoteSettings({active=true}:{active?:boolean}){
 const [open,setOpen]=useState(false);
 return <><details className="phone-remote-settings" onToggle={event=>setOpen(event.currentTarget.open)}>
  <summary>{t("Пульт на телефоне")}</summary>
  <PhoneRemoteControls active={active&&open} hidden={!open}/>
 </details><JoinMusicRoom/></>;
}

function PhoneRemoteControls({active,quick=false,hidden=false}:{active:boolean;quick?:boolean;hidden?:boolean}){
 const [info,setInfo]=useState<RemoteInfo>();const [adapter,setAdapter]=useState('');const [port,setPort]=useState(47831);const [startup,setStartup]=useState(true);
 const [invite,setInvite]=useState<Invitation>();const [qr,setQr]=useState<{url:string;source:string}>();const [dirty,setDirty]=useState(false);const [now,setNow]=useState(Date.now());
 const {run,busy,error}=useAction();
 function accept(next:RemoteInfo,reset=false){setInfo(next);if(reset){setAdapter(next.adapters.find(a=>a.id===next.adapterId)?.id??next.adapters[0]?.id??'');setPort(next.port);setStartup(quick||next.enabled?next.startup.enabled:true);setDirty(false);}}
 useEffect(()=>{
  if(!active||!nativeAvailable)return;let alive=true;let timer:ReturnType<typeof setTimeout>;let initial=true;
  async function poll(){try{const next=await invoke<RemoteInfo>('remote.get');if(alive){
   if(next.access.inviteExpires!==undefined)setInvite(current=>current?.expires===next.access.inviteExpires?current:undefined);
   setInfo(next);if(initial){accept(next,true);initial=false;}setNow(Date.now());}}catch{}finally{if(alive)timer=setTimeout(poll,2000);}}
  void run(async()=>{const next=await invoke<RemoteInfo>('remote.get');if(alive){
   accept(next,true);initial=false;
   if(quick&&next.running&&!next.room&&!next.access.pending.length){
    const current=await invoke<Invitation>('remote.invite',{reuse:true});
    if(alive){setInvite(current);setNow(Date.now());}
   }
  }}).then(()=>{if(alive)timer=setTimeout(poll,2000);});
  return()=>{alive=false;clearTimeout(timer);};
 },[active]);
 const inviteUrl=info?.running&&info.url
  ?info.room?info.url:invite?.url.startsWith(info.url+'#')?invite.url:undefined
  :undefined;
 useEffect(()=>{
  if(!inviteUrl)return;
  let alive=true;
  void QRCode.toString(inviteUrl,{type:'svg',margin:4,color:{dark:'#101416',light:'#ffffff'},errorCorrectionLevel:'M'}).then(svg=>{
   if(alive)setQr({url:inviteUrl,source:`data:image/svg+xml;charset=utf-8,${encodeURIComponent(svg)}`});
  }).catch(()=>{if(alive)setQr(undefined);});
  return()=>{alive=false;};
 },[inviteUrl]);
 async function requestInvite(){setInvite(await invoke<Invitation>('remote.invite'));setNow(Date.now());}
 async function configure(enabled:boolean){await run(async()=>{const next=await invoke<RemoteInfo>(enabled?'remote.setup':'remote.configure',{...enabled?{}:{enabled:false},adapterId:adapter,port,startup});accept(next,true);setInvite(undefined);if(next.running&&!next.room)await requestInvite();});}
 async function createInvite(){await run(requestInvite);}
 async function decide(id:string,approved:boolean,permissions?:RoomPermissions){await run(async()=>accept(await invoke<RemoteInfo>('remote.decide',{id,approved,...permissions})));}
 async function saveRoom(room:Omit<MusicRoom,'id'>|null){await run(async()=>{accept(await invoke<RemoteInfo>('remote.room',{enabled:!!room,...room}));setInvite(undefined);});}
 async function enableConfiguredNetwork(){await run(async()=>{const next=await invoke<RemoteInfo>('remote.configure',{enabled:true,adapterId:adapter,port,startup});accept(next,true);if(next.running&&!next.room)await requestInvite();});}
 async function revoke(id:string){await run(async()=>accept(await invoke<RemoteInfo>('remote.revoke',{id})));}
 async function setPermissions(id:string,permissions:RoomPermissions){
  await run(async()=>accept(await invoke<RemoteInfo>('remote.permissions',{id,...permissions})));
 }
 const expired=!info?.room&&invite&&new Date(invite.expires).getTime()<=now;
 const [browser,setBrowser]=useState('Chrome');
 const [registered,setRegistered]=useState('');
 const connected=info?.browsers?.includes(browser);
 const [addonUpdated,setAddonUpdated]=useState(false);
 const nextMusic=info?.nextMusic?.available&&<>
  <div className="actions"><button type="button" disabled={busy} onClick={()=>void run(async()=>{
   await invoke('remote.nextMusic.connect');
   setAddonUpdated(true);
   accept(await invoke<RemoteInfo>('remote.get'));
  })}>{t(info.nextMusic.installed?"Обновить дополнение Next Music":"Подключить Next Music")}</button></div>
  {addonUpdated&&<p role="status">{t("Включите дополнения в Next Music. Если плеер открыт, перезапустите его.")}</p>}
 </>;
 const extension=<>
   <div className="actions"><button type="button" disabled={busy} onClick={()=>void run(async()=>{await invoke('remote.extension.download');})}>{t("Скачать расширение для Яндекс Музыки")}</button></div>
   <label>{t("Браузер на этом ПК")}<select value={browser} disabled={busy} onChange={event=>setBrowser(event.target.value)}>
    {['Chrome','Edge','Vivaldi'].map(value=><option key={value}>{value}</option>)}
   </select></label>
   {connected?<p role="status">{t("Расширение подключено")} · {browser}</p>:
    <div className="actions"><button type="button" disabled={busy} onClick={()=>void run(async()=>{
     await invoke('remote.extension.register',{browser});setRegistered(browser);
    })}>{t("Подключить расширение")} · {browser}</button></div>}
   {!connected&&registered===browser&&<p role="status">{t("Запустите SideWidget и откройте расширение. Метка ON на значке подтверждает подключение.")}</p>}
   <details className="music-extension-help">
    <summary>{t("Как установить расширение")}</summary>
    <ol>
     <li>{t("Распакуйте скачанный ZIP в папку, где расширение будет храниться постоянно.")}</li>
     <li>{t("Откройте {edge} в Edge или {chrome} в Chrome. Включите режим разработчика.",{edge:'edge://extensions',chrome:'chrome://extensions'})}</li>
     <li>{t("Нажмите «Загрузить распакованное расширение» и выберите папку с файлом manifest.json.")}</li>
     <li>{t("Откройте Яндекс Музыку в том же профиле браузера. Нажмите значок расширения, чтобы открыть плеер.")}</li>
    </ol>
    <p>{t("Для обновления распакуйте новый ZIP в ту же папку, нажмите «Перезагрузить» на карточке расширения и обновите вкладку Яндекс Музыки.")}</p>
    <details><summary>PowerShell</summary>
    <p>{t("Для запуска треков из SideWidget откройте PowerShell в папке расширения. Укажите путь к своему SideWidget.App.exe. Для Edge замените Chrome на Edge.")}</p>
    <code>{'.\\Register-NativeHost.ps1 -SideWidgetExecutable "C:\\Apps\\SideWidget\\SideWidget.App.exe" -Browser Chrome'}</code></details>
    <p>{t("Запустите SideWidget и откройте расширение. Метка ON на значке подтверждает подключение.")}</p>
   </details>
 </>;
 const network=info&&<>
  <label>{t("Домашний сетевой адаптер")}<select value={adapter} disabled={busy} onChange={e=>{setAdapter(e.target.value);setDirty(true);}}><option value="" disabled>{t("Выберите Wi-Fi или Ethernet")}</option>{info.adapters.map(a=><option key={a.id+':'+a.address} value={a.id}>{a.name} · {a.address}</option>)}</select></label>
  {!info.adapters.length&&<Notice>{t("Подключите ПК к домашнему роутеру через Wi-Fi или Ethernet. В VPN разрешите доступ к LAN.")}</Notice>}
  <label className="checkbox"><input type="checkbox" checked={startup} disabled={busy} onChange={e=>{setStartup(e.target.checked);setDirty(true);}}/>{t("Запускать SideWidget при входе в Windows")}</label>
  {info.startup.message&&<Notice>{t(info.startup.message)}</Notice>}
  <details><summary>{t("Сетевой порт")}</summary><label>HTTP<input type="number" min={1024} max={65535} value={port} disabled={busy} onChange={e=>{setPort(Number(e.target.value));setDirty(true);}}/></label></details>
 </>;
 if(hidden)return null;
 return <div className="phone-remote-content">
  {!nativeAvailable?<p>{t("Настройка доступна в SideWidget для Windows.")}</p>:<>
   {!quick&&<><p>{t("Управляйте музыкой с телефона в домашней сети. Подключите телефон один раз — затем пульт запомнит доступ.")}</p>{extension}</>}
   {info&&<><p role="status">{info.running?t("Пульт доступен в домашней сети"):info.enabled?t("Пульт включён, ожидает сеть"):t("Пульт выключен")}</p>
    {!info.running&&<small>{t("Включайте пульт только в доверенной сети. HTTP не шифрует данные.")}</small>}
    {nextMusic}
    {(!quick||!info.running)&&network}
    <div className="actions">
     {info.running&&!info.room&&<button type="button" className={quick&&!dirty?'primary':undefined} disabled={busy} onClick={()=>void createInvite()}>{t("Новый QR подключения")}</button>}
     <button type="button" className={!quick||!info.running||dirty?'primary':undefined} disabled={busy||!adapter&&(!info.running||dirty)} onClick={()=>void configure(!info.running||dirty)}>{busy?t("Настраиваем…"):info.running?(dirty?t("Применить настройки"):t("Выключить пульт")):t("Настроить сеть и подключить телефон")}</button>
    </div>
    {info.message&&<Notice error>{info.message}</Notice>}
    {!info.running&&<div className="actions"><button type="button" disabled={busy||!adapter} onClick={()=>void enableConfiguredNetwork()}>{t("Включить в уже настроенной сети")}</button></div>}
    {info.discoveryError&&<Notice>{t(info.discoveryError)}</Notice>}
    {info.running&&<>
     {inviteUrl&&<div className="remote-qr">
      {expired?<Notice>{t("QR истёк. Нажмите «Новый QR подключения».")}</Notice>:<>
       {qr?.url===inviteUrl&&<img src={qr.source} width={quick?216:256} height={quick?216:256} alt={t("QR подключения телефона к SideWidget")}/>}
       {!info.room&&<small>{t("Сканируйте камерой телефона. Запрос действует пять минут.")}</small>}
       <input aria-label={t("Ссылка подключения телефона")} readOnly value={inviteUrl} onFocus={e=>e.currentTarget.select()}/>
       <CopyButton text={inviteUrl} label={t("Скопировать ссылку подключения")}/>
      </>}
     </div>}
     {(!quick&&!info.room||!inviteUrl||expired)&&<><label>{t("Адрес пульта")}<input readOnly value={info.url||''} onFocus={e=>e.currentTarget.select()}/></label><div className="actions"><CopyButton text={info.url||''} label={t("Скопировать ссылку пульта")}/></div></>}
     {!quick&&<small>{t("Закрепите IP компьютера в настройках DHCP роутера, чтобы ссылка не менялась. После запуска ПК откройте пульт на телефоне — связь восстановится сама.")}</small>}
     {!quick&&<small>{t("VPN не меняет выбранный адаптер. Если его kill switch блокирует домашнюю сеть, разрешите LAN в VPN. В Windows Firewall разрешите SideWidget только для частной сети.")}</small>}
    </>}
    {info.access.pending.map(p=><div className="remote-device" key={p.id}><strong>{p.name}</strong><p>{t(info.room?"Сверьте код на устройстве:":"Сверьте код на телефоне:")} <b className="remote-pair-code">{p.code}</b></p><RoomApproval id={p.id} busy={busy} decide={(id,approved,permissions)=>void decide(id,approved,permissions)}/></div>)}
    {info.access.devices.length>0&&<h3>{t("Подключённые устройства")}</h3>}
    {info.access.devices.map(d=><div className="remote-device" key={d.id}>
     <div><strong>{d.name}</strong><small>{t("Последняя связь: {time}",{time:new Date(d.lastSeen).toLocaleString(locale())})}</small></div>
     <button type="button" disabled={busy} onClick={()=>void revoke(d.id)}>{t("Отозвать доступ")}</button>
     {d.permissions&&<details className="remote-device-permissions"><summary>{t("Права доступа")}</summary><DevicePermissions permissions={d.permissions} busy={busy} onChange={permissions=>void setPermissions(d.id,permissions)}/></details>}
    </div>)}
    {quick&&info.running&&<details><summary>{t("Настройки сети")}</summary><div className="phone-remote-content">{network}</div></details>}
    {quick&&extension}
    {info.running&&<HostMusicRoom nextMusic={info.nextMusic?.installed} browsers={info.browsers} key={info.room?.id||'new'} room={info.room} busy={busy} onSave={room=>void saveRoom(room)}/>}
   </>}{!info&&!error&&<Notice>{t("Получаем настройки…")}</Notice>}
  </>}{error&&<Notice error>{error}</Notice>}
 </div>;
}
