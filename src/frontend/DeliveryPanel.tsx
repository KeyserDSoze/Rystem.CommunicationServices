import React,{useState} from "react";
import {Button,H2,Paragraph,XStack,YStack} from "tamagui";
import {AdminField} from "./AdminField";
import * as api from "./api";
import {Language,TextKey,translate} from "./i18n";
import {RelayFields,testText,useRelayForm} from "./RelayFields";

export const transportTexts:Record<api.TransportKind,TextKey>={platform_relay:"transportPlatform",tenant_relay:"transportTenant",direct:"transportDirect"};

export function DeliveryPanel({language,dark,busy,perform}:{
 language:Language;dark:boolean;busy:boolean;perform:(action:()=>Promise<void>,authenticated?:boolean)=>Promise<void>;
}){
 const [view,setView]=useState<api.Transport|null>(null);
 const [choice,setChoice]=useState<api.TransportKind|null>(null);
 const [hours,setHours]=useState("");
 const [saved,setSaved]=useState(false);
 const [result,setResult]=useState<api.RelayTestResult|null>(null);
 const form=useRelayForm();
 const t=(key:TextKey)=>translate(language,key);
 const show=(next:api.Transport)=>{
   setView(next);setChoice(next.selected&&next.allowed.includes(next.selected)?next.selected:null);
   setHours(String(next.retryWindowHours));form.show(next.relay);
 };
 const reload=async()=>{setView(null);setSaved(false);setResult(null);show(await api.readTransport());};
 const window=/^[1-9][0-9]{0,2}$/.test(hours)&&Number(hours)<=120?Number(hours):0;
 const save=()=>{
   if(!view||!choice)return;
   const input={selected:choice,relay:choice==="tenant_relay"?form.input():null,retryWindowHours:window,
     returnPathMode:view.returnPathMode,expectedRevision:view.revision};
   form.setPassword("");
   void perform(async()=>{setSaved(false);setResult(null);show(await api.saveTransport(input));setSaved(true);},true);
 };
 const status=view&&(view.status==="selected"&&view.selected?t("deliveryInUse")+": "+t(transportTexts[view.selected]):
   t(view.status==="not_allowed"?"deliveryNotAllowed":view.status==="unavailable"?"deliveryUnavailable":"deliveryNotConfigured"));
 return <YStack gap="$3">
   <H2 size="$6">{t("delivery")}</H2>
   <Button disabled={busy} onPress={()=>void perform(reload,true)}>{t("loadDelivery")}</Button>
   {view&&<>
     <Paragraph fontWeight="600" testID="delivery-status">{status}</Paragraph>
     {view.allowed.length===0&&<Paragraph>{t("noTransportAllowed")}</Paragraph>}
     <XStack flexWrap="wrap" gap="$2">{view.allowed.map(kind=><Button key={kind} size="$3" disabled={busy}
       accessibilityState={{selected:choice===kind}} variant={choice===kind?undefined:"outlined"} onPress={()=>{setChoice(kind);setSaved(false);}}>{t(transportTexts[kind])}</Button>)}</XStack>
     {choice==="platform_relay"&&<Paragraph>{t("transportPlatformHelp")}</Paragraph>}
     {choice==="tenant_relay"&&<><Paragraph>{t("transportTenantHelp")}</Paragraph><RelayFields form={form} language={language} dark={dark} busy={busy}/></>}
     <AdminField label={t("retryWindow")} value={hours} onChange={setHours} dark={dark} busy={busy} maxLength={3}/>
     <Button disabled={busy||!choice||!window||(choice==="tenant_relay"&&!form.valid)} onPress={save}>{t("saveDelivery")}</Button>
     {saved&&<Paragraph>{t("deliverySaved")}</Paragraph>}
     {view.relay&&<YStack gap="$2">
       <Paragraph size="$2">{t("testSavedOnly")}</Paragraph>
       <Button disabled={busy} onPress={()=>void perform(async()=>{setResult(null);setResult(await api.testTransport());},true)}>{t("testConnection")}</Button>
       {result&&<Paragraph>{t(testText(result))}</Paragraph>}
     </YStack>}
   </>}
 </YStack>;
}
