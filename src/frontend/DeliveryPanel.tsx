import React,{useState} from "react";
import {Paragraph,XStack,YStack} from "tamagui";
import {Action,Card} from "./ui";
import {AdminField} from "./AdminField";
import {useAutoLoad} from "./useAutoLoad";
import * as api from "./api";
import {Language,TextKey,translate} from "./i18n";
import {RelayFields,ReturnPathChoice,testText,useRelayForm} from "./RelayFields";
import {SenderReadinessPanel} from "./SenderReadinessPanel";

export const transportTexts:Record<api.TransportKind,TextKey>={platform_relay:"transportPlatform",tenant_relay:"transportTenant",direct:"transportDirect"};

export function DeliveryPanel({language,dark,busy,perform}:{
 language:Language;dark:boolean;busy:boolean;perform:(action:()=>Promise<void>,authenticated?:boolean)=>Promise<void>;
}){
 const [view,setView]=useState<api.Transport|null>(null);
 const [choice,setChoice]=useState<api.TransportKind|null>(null);
 const [hours,setHours]=useState("");
 const [returnPath,setReturnPath]=useState<api.ReturnPathMode>("sender");
 const [saved,setSaved]=useState(false);
 const [result,setResult]=useState<api.RelayTestResult|null>(null);
 const form=useRelayForm();
 const t=(key:TextKey)=>translate(language,key);
 const show=(next:api.Transport)=>{
   setView(next);setChoice(next.selected&&next.allowed.includes(next.selected)?next.selected:null);
   setHours(String(next.retryWindowHours));setReturnPath(next.returnPathMode);form.show(next.relay);
 };
 const reload=async()=>{setView(null);setSaved(false);setResult(null);show(await api.readTransport());};
 useAutoLoad(busy,perform,reload);
 const window=/^[1-9][0-9]{0,2}$/.test(hours)&&Number(hours)<=120?Number(hours):0;
 const save=()=>{
   if(!view||!choice)return;
   const input={selected:choice,relay:choice==="tenant_relay"?form.input():null,retryWindowHours:window,
     returnPathMode:returnPath,expectedRevision:view.revision};
   form.setPassword("");
   void perform(async()=>{setSaved(false);setResult(null);show(await api.saveTransport(input));setSaved(true);},true);
 };
 const status=view&&(view.status==="selected"&&view.selected?t("deliveryInUse")+": "+t(transportTexts[view.selected]):
   t(view.status==="not_allowed"?"deliveryNotAllowed":view.status==="unavailable"?"deliveryUnavailable":"deliveryNotConfigured"));
 return <YStack gap="$3">
   <Action disabled={busy} onPress={()=>void perform(reload,true)}>{t("loadDelivery")}</Action>
   {view&&<>
     <Card>
     <Paragraph fontWeight="700" testID="delivery-status">{status}</Paragraph>
     {view.allowed.length===0&&<Paragraph>{t("noTransportAllowed")}</Paragraph>}
     <XStack flexWrap="wrap" gap="$2">{view.allowed.map(kind=><Action key={kind} disabled={busy} pressed={choice===kind} onPress={()=>{setChoice(kind);setSaved(false);}}>{t(transportTexts[kind])}</Action>)}</XStack>
     {choice==="platform_relay"&&<Paragraph>{t("transportPlatformHelp")}</Paragraph>}
     {choice==="tenant_relay"&&<><Paragraph>{t("transportTenantHelp")}</Paragraph><RelayFields form={form} language={language} dark={dark} busy={busy}/>
       <ReturnPathChoice value={returnPath} onChange={value=>{setReturnPath(value);setSaved(false);}} language={language} busy={busy}/></>}
     {choice==="direct"&&<Paragraph>{t("transportDirectHelp")}</Paragraph>}
     <AdminField label={t("retryWindow")} value={hours} onChange={setHours} dark={dark} busy={busy} maxLength={3}/>
     <Action kind="primary" disabled={busy||!choice||!window||(choice==="tenant_relay"&&!form.valid)} onPress={save}>{t("saveDelivery")}</Action>
     {saved&&<Paragraph>{t("deliverySaved")}</Paragraph>}
     </Card>
     {view.relay&&<Card>
       <Paragraph size="$2">{t("testSavedOnly")}</Paragraph>
       <Action disabled={busy} onPress={()=>void perform(async()=>{setResult(null);setResult(await api.testTransport());},true)}>{t("testConnection")}</Action>
       {result&&<Paragraph>{t(testText(result))}</Paragraph>}
     </Card>}
     {choice==="direct"&&<SenderReadinessPanel language={language} busy={busy} perform={perform}/>}
   </>}
 </YStack>;
}
