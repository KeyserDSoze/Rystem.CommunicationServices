import React,{useState} from "react";
import {Button,H2,Paragraph,YStack} from "tamagui";
import * as api from "./api";
import {transportTexts} from "./DeliveryPanel";
import {Language,TextKey,translate} from "./i18n";
import {RelayFields,testText,useRelayForm} from "./RelayFields";

/** Platform administrator only: the platform relay and what each organization may use. */
export function DeliveryPlatformPanel({language,dark,busy,perform}:{
 language:Language;dark:boolean;busy:boolean;perform:(action:()=>Promise<void>,authenticated?:boolean)=>Promise<void>;
}){
 const [relay,setRelay]=useState<api.PlatformRelay|null>(null);
 const [relaySaved,setRelaySaved]=useState(false);
 const [result,setResult]=useState<api.RelayTestResult|null>(null);
 const [items,setItems]=useState<api.OrganizationStatus[]|null>(null);
 const [policy,setPolicy]=useState<api.DeliveryPolicy|null>(null);
 const [allowed,setAllowed]=useState<api.TransportKind[]>([]);
 const [optionsSaved,setOptionsSaved]=useState(false);
 const form=useRelayForm();
 const t=(key:TextKey)=>translate(language,key);
 const showRelay=(next:api.PlatformRelay)=>{setRelay(next);form.show(next.relay);};
 const loadRelay=async()=>{setRelay(null);setRelaySaved(false);setResult(null);showRelay(await api.readPlatformRelay());};
 const saveRelay=()=>{
   if(!relay)return;
   const input=form.input(),mode=relay.returnPathMode,revision=relay.revision;
   form.setPassword("");
   void perform(async()=>{setRelaySaved(false);setResult(null);showRelay(await api.savePlatformRelay(input,mode,revision));setRelaySaved(true);},true);
 };
 const showPolicy=(next:api.DeliveryPolicy)=>{setPolicy(next);setAllowed(next.allowed);};
 const loadOrganizations=async(after?:string)=>{setPolicy(null);setOptionsSaved(false);setItems(null);setItems(await api.listOrganizations(after));};
 const toggle=(kind:api.TransportKind)=>{setOptionsSaved(false);setAllowed(current=>current.includes(kind)?current.filter(x=>x!==kind):[...current,kind]);};
 return <YStack gap="$3">
   <H2 size="$6">{t("platformDelivery")}</H2>
   <Paragraph fontWeight="600">{t("platformRelay")}</Paragraph>
   <Button disabled={busy} onPress={()=>void perform(loadRelay,true)}>{t("loadPlatformRelay")}</Button>
   {relay&&<>
     <Paragraph>{t(relay.source==="portal"?"relaySourcePortal":"relaySourceDeployment")}</Paragraph>
     <RelayFields form={form} language={language} dark={dark} busy={busy}/>
     <Button disabled={busy||!form.valid} onPress={saveRelay}>{t("savePlatformRelay")}</Button>
     {relaySaved&&<Paragraph>{t("platformRelaySaved")}</Paragraph>}
     {relay.relay&&<YStack gap="$2">
       <Paragraph size="$2">{t("testSavedOnly")}</Paragraph>
       <Button disabled={busy} onPress={()=>void perform(async()=>{setResult(null);setResult(await api.testPlatformRelay());},true)}>{t("testPlatformRelay")}</Button>
       {result&&<Paragraph>{t(testText(result))}</Paragraph>}
     </YStack>}
   </>}
   <Paragraph fontWeight="600">{t("organizationDelivery")}</Paragraph>
   <Button disabled={busy} onPress={()=>void perform(()=>loadOrganizations(),true)}>{t("loadOrganizations")}</Button>
   {items?.length===0&&<Paragraph>{t("noOrganizations")}</Paragraph>}
   {items?.map(x=><YStack key={x.id} borderWidth={1} borderColor="$borderColor" padding="$3" borderRadius="$4" gap="$2">
     <Paragraph fontWeight="600">{x.name}</Paragraph>
     {policy?.organizationId===x.id?<>
       <Paragraph>{t("selectedByOrganization")}: {t(policy.selected?transportTexts[policy.selected]:"noSelection")}</Paragraph>
       {(["platform_relay","tenant_relay"] as const).map(kind=><Button key={kind} size="$3" disabled={busy}
         accessibilityState={{selected:allowed.includes(kind)}} variant={allowed.includes(kind)?undefined:"outlined"}
         onPress={()=>toggle(kind)}>{t(kind==="platform_relay"?"allowPlatform":"allowTenant")+(allowed.includes(kind)?" ✓":"")}</Button>)}
       <Button disabled={busy} onPress={()=>void perform(async()=>{setOptionsSaved(false);showPolicy(await api.saveDeliveryPolicy(x.id,allowed,policy.revision));setOptionsSaved(true);},true)}>{t("saveOptions")}</Button>
       {optionsSaved&&<Paragraph>{t("optionsSaved")}</Paragraph>}
     </>:<Button size="$3" disabled={busy} onPress={()=>void perform(async()=>{setPolicy(null);setOptionsSaved(false);showPolicy(await api.readDeliveryPolicy(x.id));},true)}>{t("deliveryOptions")}</Button>}
   </YStack>)}
   {items?.length===50&&<Button disabled={busy} onPress={()=>void perform(()=>loadOrganizations(items[49].id),true)}>{t("nextPage")}</Button>}
 </YStack>;
}
