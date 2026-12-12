import {t} from './i18n';

export type Track = {id:string;url:string;title?:string|null};
export type Entry = {id:string;url?:string|null;title:string;artist:string;updated:string;sent:boolean;played:boolean};
export type Filter = 'all'|'sent'|'played';

export function trackName(item:Track|Entry) {
 return item.title?.trim()||t("Трек {id}",{id:item.url?.split('/').pop()||''});
}
export function searchLink(entry:Entry) {
 // Keep both fields in a link within the desktop bridge limit, even with multi-byte text.
 const text=[entry.artist,entry.title].filter(Boolean).map(value=>[...value].slice(0,80).join('')).join(' ');
 return 'https://music.yandex.ru/search?'+new URLSearchParams({text}).toString().replaceAll('+','%20');
}

export function filterHistory(entries:Entry[]|null|undefined, filter:Filter, query:string) {
 const search=query.trim().toLocaleLowerCase();
 return entries?.filter(entry=>(filter==='all'||entry[filter])&&
  (!search||[trackName(entry),entry.artist,entry.url].join(' ').toLocaleLowerCase().includes(search)));
}

export function historyDetail(entry:Entry,time:Intl.DateTimeFormat) {
 const when=new Date(entry.updated);
 return [entry.sent&&t("Прислали"),entry.played&&t("Играли"),
          !entry.sent&&!entry.played&&t("Добавлен"),Number.isFinite(when.getTime())&&time.format(when)].filter(Boolean).join(' · ');
}
