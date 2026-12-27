import React,{createContext,useContext,useState} from "react";
import {Paragraph,YStack} from "tamagui";
import * as api from "./api";
import {Language,TextKey,translate} from "./i18n";
import {Action,Actions,Muted} from "./ui";

/** The services of the signed-in organization and the one chosen in the portal; "" is all of them. */
export interface Services {list:api.Service[];selected:string;select:(id:string)=>void;reload:()=>Promise<void>}
export const ServiceContext=createContext<Services>({list:[],selected:"",select:()=>{},reload:async()=>{}});

/** An organization with one service sees nothing of them: no choice, no label and no service in any request. */
export function useServices(language:Language){
  const {list,selected,select,reload}=useContext(ServiceContext);
  const t=(key:TextKey)=>translate(language,key);
  const many=list.length>1;
  const current=many?list.find(x=>x.id===selected):undefined;
  const name=(x:{name:string;archived:boolean})=>x.archived?t("svcArchivedName").replace("%s",x.name):x.name;
  const of=(id:string|undefined)=>many?list.find(x=>x.id===id):undefined;
  return {t,list,many,reload,select,current,name,of,
    /** The service lists are narrowed to. */
    filter:current?.id,
    /** Which service something is of, where all of them are shown together. */
    label:(id:string|undefined)=>{const found=of(id);return found&&!current?t("svcOf").replace("%s",name(found)):null;},
    /** Beside the name of a choice, where all of them are shown together. */
    suffix:(id:string|undefined)=>{const found=of(id);return found&&!current?" · "+name(found):"";}};
}

/** Two things that may be used together: of one service, or of a server without services. */
export const together=(a:api.Scoped|undefined,b:api.Scoped|undefined)=>!a?.serviceId||!b?.serviceId||a.serviceId===b.serviceId;

function Chips({label,options,selected,busy,onSelect}:{label:string;options:{id:string;name:string}[];selected:string;busy:boolean;
  onSelect:(id:string)=>void}){
  return <Actions label={label}>
    {options.map(x=><Action key={x.id} small disabled={busy} pressed={selected===x.id} onPress={()=>onSelect(x.id)}>{x.name}</Action>)}
  </Actions>;
}

export function ServiceSelector({language,busy}:{language:Language;busy:boolean}){
  const {t,list,many,current,name,select}=useServices(language);
  if(!many)return null;
  return <YStack gap="$1">
    <Paragraph fontSize={13} fontWeight="600">{t("svcLabel")}</Paragraph>
    <Chips label={t("svcLabel")} busy={busy} selected={current?.id??""} onSelect={select}
      options={[{id:"",name:t("svcAll")},...list.map(x=>({id:x.id,name:name(x)}))]}/>
  </YStack>;
}

export function ServiceLabel({language,id}:{language:Language;id:string|undefined}){
  const text=useServices(language).label(id);
  return text?<Muted>{text}</Muted>:null;
}

/** Where something new goes: the chosen service, or one asked here when all are shown. `id` is undefined where
 * there is only one, and the server takes that. */
export function useNewService(language:Language,busy:boolean,onPick?:(id:string)=>void){
  const {t,list,many,current}=useServices(language);
  const [picked,setPicked]=useState("");
  const open=list.filter(x=>!x.archived);
  const only=open.length===1?open[0].id:"";
  const chosen=!many?undefined:current?current.id:open.some(x=>x.id===picked)?picked:only;
  const archived=current?.archived===true;
  const form=!many?null:archived?<Paragraph fontSize={14}>{t("svcArchivedNote")}</Paragraph>:current||only?null:<YStack gap="$1">
    <Paragraph fontSize={14} fontWeight="600">{t("svcFor")}</Paragraph>
    <Chips label={t("svcFor")} busy={busy} selected={chosen??""} options={open.map(x=>({id:x.id,name:x.name}))}
      onSelect={id=>{setPicked(id);onPick?.(id);}}/>
  </YStack>;
  return {id:chosen||undefined,ready:!many||!!chosen&&!archived,archived,form,reset:()=>setPicked("")};
}
