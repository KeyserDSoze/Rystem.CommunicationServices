import React,{useState} from "react";
import {Paragraph,YStack} from "tamagui";
import {AdminField} from "./AdminField";
import {Action,Card,Subtitle} from "./ui";
import {useAutoLoad} from "./useAutoLoad";
import * as api from "./api";
import {transportTexts} from "./DeliveryPanel";
import {DirectPlatformPanel} from "./DirectPlatformPanel";
import {FeedbackProvidersPanel} from "./FeedbackProvidersPanel";
import {Language,TextKey,translate} from "./i18n";
import {RelayFields,ReturnPathChoice,testText,useRelayForm} from "./RelayFields";

const allowTexts:Record<api.TransportKind,TextKey>={platform_relay:"allowPlatform",tenant_relay:"allowTenant",direct:"allowDirect"};

/** Platform administrator only: the platform relay, direct delivery and what each organization may use. */
export function DeliveryPlatformPanel({language,dark,busy,perform}:{
 language:Language;dark:boolean;busy:boolean;perform:(action:()=>Promise<void>,authenticated?:boolean)=>Promise<void>;
}){
 const [relay,setRelay]=useState<api.PlatformRelay|null>(null);
 const [relaySaved,setRelaySaved]=useState(false);
 const [returnPath,setReturnPath]=useState<api.ReturnPathMode>("sender");
 const [result,setResult]=useState<api.RelayTestResult|null>(null);
 const [items,setItems]=useState<api.OrganizationStatus[]|null>(null);
 const [policy,setPolicy]=useState<api.DeliveryPolicy|null>(null);
 const [allowed,setAllowed]=useState<api.TransportKind[]>([]);
 const [optionsSaved,setOptionsSaved]=useState(false);
 // Undefined until read.
 const [publicAddress,setPublicAddress]=useState<string|null|undefined>(undefined);
 const [address,setAddress]=useState("");
 const [addressSaved,setAddressSaved]=useState(false);
 const form=useRelayForm();
 const t=(key:TextKey)=>translate(language,key);
 const showRelay=(next:api.PlatformRelay)=>{setRelay(next);setReturnPath(next.returnPathMode);form.show(next.relay);};
 const loadRelay=async()=>{setRelay(null);setRelaySaved(false);setResult(null);showRelay(await api.readPlatformRelay());};
 const saveRelay=()=>{
   if(!relay)return;
   const input=form.input(),mode=returnPath,revision=relay.revision;
   form.setPassword("");
   void perform(async()=>{setRelaySaved(false);setResult(null);showRelay(await api.savePlatformRelay(input,mode,revision));setRelaySaved(true);},true);
 };
 const showPolicy=(next:api.DeliveryPolicy)=>{setPolicy(next);setAllowed(next.allowed);};
 const loadOrganizations=async(after?:string)=>{setPolicy(null);setOptionsSaved(false);setItems(null);setItems(await api.listOrganizations(after));};
 const showAddress=(next:string|null)=>{setPublicAddress(next);setAddress(next??"");};
 const loadAddress=async()=>{setPublicAddress(undefined);setAddressSaved(false);showAddress(await api.readPublicAddress());};
 useAutoLoad(busy,perform,async()=>{await loadRelay();await loadAddress();await loadOrganizations();});
 const toggle=(kind:api.TransportKind)=>{setOptionsSaved(false);setAllowed(current=>current.includes(kind)?current.filter(x=>x!==kind):[...current,kind]);};
 return <YStack gap="$3">
   <Subtitle>{t("platformRelay")}</Subtitle>
   <Action disabled={busy} onPress={()=>void perform(loadRelay,true)}>{t("loadPlatformRelay")}</Action>
   {relay&&<Card>
     <Paragraph>{t(relay.source==="portal"?"relaySourcePortal":"relaySourceDeployment")}</Paragraph>
     <RelayFields form={form} language={language} dark={dark} busy={busy}/>
     <ReturnPathChoice value={returnPath} onChange={value=>{setReturnPath(value);setRelaySaved(false);}} language={language} busy={busy}/>
     <Action kind="primary" disabled={busy||!form.valid} onPress={saveRelay}>{t("savePlatformRelay")}</Action>
     {relaySaved&&<Paragraph>{t("platformRelaySaved")}</Paragraph>}
     {relay.relay&&<YStack gap="$2">
       <Paragraph size="$2">{t("testSavedOnly")}</Paragraph>
       <Action disabled={busy} onPress={()=>void perform(async()=>{setResult(null);setResult(await api.testPlatformRelay());},true)}>{t("testPlatformRelay")}</Action>
       {result&&<Paragraph>{t(testText(result))}</Paragraph>}
     </YStack>}
   </Card>}
   <DirectPlatformPanel language={language} dark={dark} busy={busy} perform={perform}/>
   <FeedbackProvidersPanel language={language} dark={dark} busy={busy} perform={perform}/>
   <Subtitle>{t("unsubscribeLinks")}</Subtitle>
   <Action disabled={busy} onPress={()=>void perform(loadAddress,true)}>{t("loadPublicAddress")}</Action>
   {publicAddress!==undefined&&<Card>
     <Paragraph>{t("publicAddressHelp")}</Paragraph>
     <AdminField label={t("publicAddress")} value={address} onChange={value=>{setAddress(value);setAddressSaved(false);}} dark={dark} busy={busy} maxLength={260} keyboardType="url"/>
     <Action kind="primary" disabled={busy} onPress={()=>void perform(async()=>{setAddressSaved(false);showAddress(await api.savePublicAddress(address.trim()||null));setAddressSaved(true);},true)}>{t("savePublicAddress")}</Action>
     {addressSaved&&<Paragraph>{t("publicAddressSaved")}</Paragraph>}
   </Card>}
   <Subtitle>{t("organizationDelivery")}</Subtitle>
   <Action disabled={busy} onPress={()=>void perform(()=>loadOrganizations(),true)}>{t("loadOrganizations")}</Action>
   {items?.length===0&&<Paragraph>{t("noOrganizations")}</Paragraph>}
   {items?.map(x=><Card key={x.id} testID={"organization-"+x.name}>
     <Paragraph fontWeight="600">{x.name}</Paragraph>
     {policy?.organizationId===x.id?<>
       <Paragraph>{t("selectedByOrganization")}: {t(policy.selected?transportTexts[policy.selected]:"noSelection")}</Paragraph>
       {api.transportKinds.map(kind=><Action key={kind} disabled={busy} pressed={allowed.includes(kind)}
         onPress={()=>toggle(kind)}>{t(allowTexts[kind])+(allowed.includes(kind)?" ✓":"")}</Action>)}
       <Action kind="primary" disabled={busy} onPress={()=>void perform(async()=>{setOptionsSaved(false);showPolicy(await api.saveDeliveryPolicy(x.id,allowed,policy.revision));setOptionsSaved(true);},true)}>{t("saveOptions")}</Action>
       {optionsSaved&&<Paragraph>{t("optionsSaved")}</Paragraph>}
       {(policy.allowed.includes("direct")||policy.directPaused)&&<Action disabled={busy}
         onPress={()=>void perform(async()=>setPolicy(await api.pauseDirect(x.id,!policy.directPaused)),true)}>{t(policy.directPaused?"directResumeOrg":"directPauseOrg")}</Action>}
       {policy.directPaused&&<Paragraph>{t("directPausedOrg")}</Paragraph>}
     </>:<Action disabled={busy} onPress={()=>void perform(async()=>{setPolicy(null);setOptionsSaved(false);showPolicy(await api.readDeliveryPolicy(x.id));},true)}>{t("deliveryOptions")}</Action>}
   </Card>)}
   {items?.length===50&&<Action disabled={busy} onPress={()=>void perform(()=>loadOrganizations(items[49].id),true)}>{t("nextPage")}</Action>}
 </YStack>;
}
