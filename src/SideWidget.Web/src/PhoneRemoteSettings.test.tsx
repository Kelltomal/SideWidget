// @vitest-environment jsdom
import {act,cleanup,fireEvent,render,screen,waitFor} from '@testing-library/react';
import {afterEach,expect,it,vi} from 'vitest';
import {PhoneRemoteSettings} from './PhoneRemoteSettings';
import {RoomApproval} from './LanMusicRoom';
import {invoke} from './ui';
vi.mock('./ui',async original=>({...await original<typeof import('./ui')>(),invoke:vi.fn(),nativeAvailable:true}));
const info={enabled:false,running:false,port:47831,adapters:[{id:'home',name:'Ethernet',address:'192.168.1.10'}],startup:{enabled:false},access:{devices:[],pending:[]}};
afterEach(()=>{cleanup();vi.resetAllMocks();});
async function show(){render(<PhoneRemoteSettings/>);await act(async()=>{const details=document.querySelector('details')!;details.open=true;fireEvent(details,new Event('toggle'));});await screen.findByRole('button',{name:'Настроить сеть и подключить телефон'});}
it('configures network and enables remote with one action before generating QR',async()=>{
 const url='http://192.168.1.10:47831/';
 vi.mocked(invoke).mockImplementation(async action=>{
  if(action==='remote.get')return info;
  if(action==='remote.setup')return {...info,enabled:true,running:true,adapterId:'home',url};
  if(action==='remote.invite')return {url:url+'#invite=test',expires:new Date(Date.now()+300000).toISOString()};
  if(action==='media.get')return {sessions:[]};
  if(action==='audio.get')return {devices:[]};
 });
 await show();expect(invoke).not.toHaveBeenCalledWith('remote.setup',expect.anything());
 await act(async()=>fireEvent.click(screen.getByRole('button',{name:'Настроить сеть и подключить телефон'})));
 expect(invoke).toHaveBeenCalledWith('remote.setup',{adapterId:'home',port:47831,startup:true});
 await waitFor(()=>expect(invoke).toHaveBeenCalledWith('remote.invite'));
 expect(screen.getByText('Пульт доступен в домашней сети')).toBeTruthy();
 expect((await screen.findByAltText('QR подключения телефона к SideWidget')).getAttribute('src')).toMatch(/^data:image\/svg\+xml/);
 expect(screen.getByRole('textbox',{name:'Ссылка подключения телефона'})).toHaveProperty('value',url+'#invite=test');
});
it('does not show a ready QR after UAC cancellation',async()=>{
 vi.mocked(invoke).mockImplementation(async action=>{if(action==='remote.get')return info as never;throw new Error('Подтверждение Windows отменено.');});
 await show();await act(async()=>fireEvent.click(screen.getByRole('button',{name:'Настроить сеть и подключить телефон'})));
 expect(screen.getByRole('alert').textContent).toContain('Подтверждение Windows отменено');
 expect(vi.mocked(invoke).mock.calls.some(([action])=>action==='remote.invite')).toBe(false);
 expect(screen.queryByAltText('QR подключения телефона к SideWidget')).toBeNull();
});
it('can request the extension ZIP before the music remote is enabled',async()=>{
 vi.mocked(invoke).mockImplementation(async action=>{
  if(action==='remote.get')return info as never;
  throw new Error('Расширение ещё не опубликовано на GitHub.');
 });
 await show();
 await act(async()=>fireEvent.click(screen.getByRole('button',{name:'Скачать расширение для Яндекс Музыки'})));
 expect(invoke).toHaveBeenCalledWith('remote.extension.download');
 expect(screen.getByRole('alert').textContent).toContain('Расширение ещё не опубликовано на GitHub.');
});

it('offers installation and update instructions before the music remote is enabled',async()=>{
 vi.mocked(invoke).mockResolvedValue(info);
 await show();
 const heading=screen.getByText('Как установить расширение');
 fireEvent.click(heading);
 expect(heading.closest('details')?.open).toBe(true);
 expect(screen.getByText(/edge:\/\/extensions.*chrome:\/\/extensions/)).toBeTruthy();
 expect(screen.getByText(/нажмите «Перезагрузить» на карточке/)).toBeTruthy();
 expect(screen.getByText(/Register-NativeHost\.ps1/)).toBeTruthy();
 expect(invoke).not.toHaveBeenCalledWith('remote.extension.download');
});

it('edits permissions for an already connected room guest',async()=>{
 const room={id:'room',name:'Офис',sourceId:'player',outputId:'speaker',volumeLimit:.65};
 const guest={id:'device',name:'Ноутбук',lastSeen:new Date().toISOString(),permissions:{playback:true,volume:true,tracks:false}};
 const running={...info,enabled:true,running:true,url:'http://192.168.1.10:47831/',room,access:{devices:[guest],pending:[]}};
 vi.mocked(invoke).mockImplementation(async action=>{
  if(action==='remote.get')return running;
  if(action==='remote.permissions')return {...running,access:{devices:[{...guest,permissions:{...guest.permissions,tracks:true}}],pending:[]}};
  if(action==='media.get')return {sessions:[]};
  if(action==='audio.get')return {devices:[]};
 });
 render(<PhoneRemoteSettings/>);
 await act(async()=>{const details=document.querySelector('details')!;details.open=true;fireEvent(details,new Event('toggle'));});
 expect((await screen.findByLabelText('Ссылка подключения телефона') as HTMLInputElement).value).toBe(running.url);
 expect(invoke).not.toHaveBeenCalledWith('remote.invite');
 fireEvent.click(await screen.findByText('Права доступа'));
 const tracks=screen.getByRole<HTMLInputElement>('checkbox',{name:'Запуск треков по ссылке'});
 expect(tracks.checked).toBe(false);
 await act(async()=>fireEvent.click(tracks));
 expect(invoke).toHaveBeenCalledWith('remote.permissions',{id:'device',playback:true,volume:true,tracks:true});
 expect(tracks.checked).toBe(true);
});

it('registers only the requested browser and never accepts a path from the web view',async()=>{
 vi.mocked(invoke).mockResolvedValue(info);
 await show();
 fireEvent.change(screen.getByLabelText('Браузер на этом ПК'),{target:{value:'Edge'}});
 await act(async()=>fireEvent.click(screen.getByRole('button',{name:'Подключить расширение · Edge'})));
 expect(invoke).toHaveBeenCalledWith('remote.extension.register',{browser:'Edge'});
});
it('offers a connected browser before Windows has a media session',async()=>{
 const running={...info,enabled:true,running:true,browsers:['Edge'],url:'http://192.168.1.10:47831/'};
 vi.mocked(invoke).mockImplementation(async action=>{
  if(action==='media.get')return {sessions:[]};
  if(action==='audio.get')return {devices:[{flow:'output',name:'Колонка',id:'out',default:true}]};
  return running;
 });
 render(<PhoneRemoteSettings/>);
 await act(async()=>{const details=document.querySelector('details')!;details.open=true;fireEvent(details,new Event('toggle'));});
 const name=await screen.findByLabelText('Имя комнаты');
 fireEvent.change(name,{target:{value:'Кухня'}});
 expect(screen.getByLabelText('Проигрыватель')).toHaveProperty('value','browser:Edge');
 await act(async()=>fireEvent.click(screen.getByRole('button',{name:'Открыть комнату'})));
 expect(invoke).toHaveBeenCalledWith('remote.room',expect.objectContaining({sourceId:'browser:Edge',outputId:'out'}));
});

it('offers one-click repair when the Next Music profile has lost its add-on',async()=>{
 let installed=false;
 vi.mocked(invoke).mockImplementation(async action=>{
  if(action==='remote.nextMusic.connect'){installed=true;return {installed};}
  return {...info,nextMusic:{available:true,installed}};
 });
 await show();
 expect(invoke).not.toHaveBeenCalledWith('remote.nextMusic.connect');
 await act(async()=>fireEvent.click(screen.getByRole('button',{name:'Подключить Next Music'})));
 expect(invoke).toHaveBeenCalledWith('remote.nextMusic.connect');
 expect(screen.getByRole('button',{name:'Обновить дополнение Next Music'})).toBeTruthy();
});

it('grants history and queue edits in one choice and removes both with link access',()=>{
 const decide=vi.fn();
 render(<RoomApproval id="device" busy={false} decide={decide}/>);
 const history=screen.getByRole<HTMLInputElement>('checkbox',{name:'Управление очередью и история ПК'});
 const links=screen.getByRole<HTMLInputElement>('checkbox',{name:'Запуск треков по ссылке'});
 expect(history.checked).toBe(false);
 fireEvent.click(history);
 expect(links.checked).toBe(true);
 fireEvent.click(screen.getByRole('button',{name:'Разрешить'}));
 expect(decide).toHaveBeenLastCalledWith('device',true,{playback:true,volume:true,tracks:true,library:true});
 fireEvent.click(links);
 expect(history.checked).toBe(false);
 fireEvent.click(links);
 expect(history.checked).toBe(false);
});
