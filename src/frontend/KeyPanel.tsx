import React,{useEffect,useState} from "react";
import {AppState} from "react-native";
import {AdminField} from "./AdminField";
import {Paragraph,YStack,XStack} from "tamagui";
import {Action,Actions,Card,Muted} from "./ui";
import {useAutoLoad} from "./useAutoLoad";
import * as api from "./api";
import {CopyField} from "./CopyField";
import {Language,translate} from "./i18n";
import {ServiceLabel,useNewService,useServices} from "./services";

type Choice={grant:api.KeyGrant;label:string};
export function KeyPanel({language,dark,busy,perform}:{
 language:Language;dark:boolean;busy:boolean;perform:(action:()=>Promise<void>,authenticated?:boolean)=>Promise<void>;
}) {
 const [items,setItems]=useState<api.KeyMetadata[]>([]);
 const [loaded,setLoaded]=useState(false);
 const [confirm,setConfirm]=useState<{id:string;action:"revoke"|"rotate"}|null>(null);
 const [issuing,setIssuing]=useState(false);
 const [name,setName]=useState("");
 const [days,setDays]=useState("30");
 const [senders,setSenders]=useState<api.Sender[]>([]);
 const [groups,setGroups]=useState<api.SenderGroup[]>([]);
 const [choices,setChoices]=useState<Choice[]>([]);
 const [disclosed,setDisclosed]=useState<api.IssuedKey|null>(null);
 const [uncertain,setUncertain]=useState(false);
 const t=(key:Parameters<typeof translate>[1])=>translate(language,key);
 const clearSecret=()=>setDisclosed(null);
 useEffect(()=>{
   if(!disclosed) return;
   const timer=setTimeout(clearSecret,120000);
   const listener=AppState.addEventListener("change",state=>{if(state!=="active")clearSecret();});
   const hide=()=>{if(typeof document!=="undefined"&&document.visibilityState!=="visible")clearSecret();};
   if(typeof document!=="undefined")document.addEventListener("visibilitychange",hide);
   if(typeof window!=="undefined")window.addEventListener("pagehide",clearSecret);
   hide();
   return ()=>{clearTimeout(timer);listener.remove();if(typeof document!=="undefined")document.removeEventListener("visibilitychange",hide);if(typeof window!=="undefined")window.removeEventListener("pagehide",clearSecret);};
 },[disclosed]);
 const services=useServices(language);
 // A key is granted senders and groups of one service: they are read for the one it is made for.
 const offer=async(serviceId:string|undefined)=>{
   const [s,g]=await Promise.all([api.listSenders(undefined,serviceId),api.listGroups(undefined,serviceId)]);
   setSenders(s);setGroups(g);setChoices([]);
 };
 const target=useNewService(language,busy,id=>void perform(()=>offer(id),true));
 const offered=!services.many||!!target.id;
 const reload=async()=>{setConfirm(null);setItems(await api.listKeys(undefined,services.filter));setLoaded(true);};
 useAutoLoad(busy,perform,reload);
 const clearForm=()=>{setIssuing(false);setName("");setChoices([]);setDays("30");setConfirm(null);target.reset();};
 const disclose=(work:()=>Promise<api.IssuedKey>)=>void perform(async()=>{
   clearForm();setItems([]);setLoaded(false);setUncertain(true);
   const result=await work();
   setUncertain(false);
   if(typeof document==="undefined"||document.visibilityState==="visible")setDisclosed(result);
 },true);
 const toggle=(target:api.KeyGrant["target"],targetId:string,label:string)=>setChoices(old=>{
   if(old.some(x=>x.grant.target===target&&x.grant.targetId===targetId))return old.filter(x=>x.grant.target!==target||x.grant.targetId!==targetId);
   if(old.length>=100)return old;
   return [...old,{grant:{action:"email.send",target,targetId},label}];
 });
 const selected=(target:api.KeyGrant["target"],id:string)=>choices.some(x=>x.grant.target===target&&x.grant.targetId===id);
 const lifetime=<AdminField label={t("keyLifetime")} value={days} onChange={setDays} dark={dark} busy={busy} maxLength={3} keyboardType="number-pad"/>;
 if(disclosed)return <Card>
   <Paragraph accessibilityRole="alert">{t("secretWarning")}</Paragraph>
   <Paragraph fontWeight="600">{disclosed.key.name}</Paragraph>
   <CopyField language={language} label={t("keySecret")} value={disclosed.secret}/>
   <Action kind="primary" onPress={clearSecret}>{t("dismissSecret")}</Action>
 </Card>;
 return <YStack gap="$3">
   {uncertain&&<Paragraph accessibilityRole="alert">{t("uncertainKey")}</Paragraph>}
   <Actions>
   <Action disabled={busy} onPress={()=>void perform(reload,true)}>{t("loadKeys")}</Action>
   <Action kind="primary" disabled={busy||issuing||!!confirm||uncertain||target.archived} onPress={()=>void perform(async()=>{
     if(offered)await offer(target.id);else{setSenders([]);setGroups([]);setChoices([]);}setIssuing(true);
   },true)}>{t("newKey")}</Action>
   {uncertain&&loaded&&<Action disabled={busy} onPress={()=>setUncertain(false)}>{t("reviewedKeys")}</Action>}
   </Actions>
   {issuing&&<Card>
     <AdminField label={t("keyName")} value={name} onChange={setName} dark={dark} busy={busy} maxLength={80}/>
     {lifetime}
     {target.form}
     {offered&&<><Paragraph>{t("grantHelp")}</Paragraph>
     <Paragraph fontSize={14} fontWeight="600">{t("senders")}</Paragraph>
     <Actions>{senders.filter(s=>s.enabled).map(s=><Action key={s.id} disabled={busy} pressed={selected("sender",s.id)} onPress={()=>toggle("sender",s.id,s.address)}>{s.address}{selected("sender",s.id)?" ✓":""}</Action>)}</Actions>
     {senders.length===50&&<Action disabled={busy} onPress={()=>void perform(async()=>setSenders(await api.listSenders(senders[49].id,target.id)),true)}>{t("nextSenders")}</Action>}
     <Paragraph fontSize={14} fontWeight="600">{t("groups")}</Paragraph>
     {!groups.some(g=>g.enabled)&&<Muted>{t("noGroups")}</Muted>}
     <Actions>{groups.filter(g=>g.enabled).map(g=><Action key={g.id} disabled={busy} pressed={selected("group",g.id)} onPress={()=>toggle("group",g.id,g.name)}>{g.name}{selected("group",g.id)?" ✓":""}</Action>)}</Actions>
     {groups.length===50&&<Action disabled={busy} onPress={()=>void perform(async()=>setGroups(await api.listGroups(groups[49].id,target.id)),true)}>{t("nextGroups")}</Action>}</>}
     <Paragraph>{t("selectedGrants")}: {choices.length}</Paragraph>
     {choices.map(c=><Action kind="quiet" key={c.grant.target+c.grant.targetId} disabled={busy} onPress={()=>toggle(c.grant.target,c.grant.targetId,c.label)}>{t("removeGrant")}: {t(c.grant.target==="sender"?"senderGrant":"groupGrant")} · {c.label}</Action>)}
     <Actions><Action kind="primary" disabled={busy||!api.validAdminName(name)||!api.validLifetime(days)||choices.length===0}
       onPress={()=>disclose(()=>api.issueKey(name,Number(days),choices.map(c=>c.grant)))}>{t("issueKey")}</Action>
     <Action kind="quiet" disabled={busy} onPress={clearForm}>{t("cancel")}</Action></Actions>
   </Card>}
   {loaded&&items.length===0&&<Paragraph>{t("noKeys")}</Paragraph>}
   {items.map(x=><Card key={x.id}>
     <Paragraph fontSize={17} fontWeight="700">{x.name}</Paragraph>
     <ServiceLabel language={language} id={x.serviceId}/>
     <CopyField language={language} label={t("keyId")} value={x.id}/>
     <Paragraph>{t(x.revokedAt?"revoked":Date.parse(x.expiresAt)<=Date.now()?"expired":"activeKey")}</Paragraph>
     <Paragraph>{t("expires")}: {new Date(x.expiresAt).toLocaleString(language)}</Paragraph>
     {x.replacedBy&&<Paragraph>{t("replacement")}: {x.replacedBy}</Paragraph>}
     {x.grants.map(g=><Paragraph key={g.target+g.targetId}>{g.action} · {t(g.target==="sender"?"senderGrant":"groupGrant")} · {g.targetId}</Paragraph>)}
     {!x.revokedAt&&(confirm?.id===x.id?<><Paragraph>{t(confirm.action==="rotate"?"rotateWarning":"revokeWarning")}</Paragraph>
       {confirm.action==="rotate"&&lifetime}
       <XStack flexWrap="wrap" gap="$2">
       {confirm.action==="rotate"?<Action kind="primary" disabled={busy||!api.validLifetime(days)} onPress={()=>disclose(()=>api.rotateKey(x,Number(days)))}>{t("confirmRotate")}</Action>:
       <Action kind="danger" disabled={busy} onPress={()=>void perform(async()=>{setConfirm(null);await api.revokeKey(x.id);await reload();},true)}>{t("confirmRevoke")}</Action>}
       <Action kind="quiet" disabled={busy} onPress={clearForm}>{t("cancel")}</Action>
       </XStack></>:<XStack flexWrap="wrap" gap="$2">
       <Action kind="danger" disabled={busy||issuing||!!confirm} onPress={()=>setConfirm({id:x.id,action:"revoke"})}>{t("revoke")}</Action>
       {Date.parse(x.expiresAt)>Date.now()&&<Action disabled={busy||issuing||!!confirm||uncertain} onPress={()=>{setDays("30");setConfirm({id:x.id,action:"rotate"});}}>{t("rotateKey")}</Action>}
       </XStack>)}
   </Card>)}
   {items.length===50&&<Action disabled={busy||issuing||!!confirm} onPress={()=>void perform(async()=>{setConfirm(null);setItems(await api.listKeys(items[49].id,services.filter));},true)}>{t("nextPage")}</Action>}
 </YStack>;
}
