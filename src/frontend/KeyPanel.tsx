import React,{useEffect,useState} from "react";
import {TextInput,AppState} from "react-native";
import {Button,H2,Paragraph,YStack,XStack} from "tamagui";
import * as api from "./api";
import {CopyField} from "./CopyField";
import {Language,translate} from "./i18n";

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
 const reload=async()=>{setConfirm(null);setItems(await api.listKeys());setLoaded(true);};
 const clearForm=()=>{setIssuing(false);setName("");setChoices([]);setDays("30");setConfirm(null);};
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
 const fieldStyle={minHeight:46,padding:12,borderWidth:1,borderRadius:8,borderColor:dark?"#64748b":"#94a3b8",color:dark?"#f8fafc":"#172033"};
 const lifetime=<><Paragraph>{t("keyLifetime")}</Paragraph><TextInput accessibilityLabel={t("keyLifetime")} value={days} onChangeText={setDays} editable={!busy} maxLength={3} keyboardType="number-pad" style={fieldStyle}/></>;
 if(disclosed)return <YStack gap="$3"><H2 size="$6">{t("apiKeys")}</H2>
   <Paragraph accessibilityRole="alert">{t("secretWarning")}</Paragraph>
   <Paragraph fontWeight="600">{disclosed.key.name}</Paragraph>
   <CopyField language={language} label={t("keySecret")} value={disclosed.secret}/>
   <Button onPress={clearSecret}>{t("dismissSecret")}</Button>
 </YStack>;
 return <YStack gap="$3">
   <H2 size="$6">{t("apiKeys")}</H2>
   {uncertain&&<Paragraph accessibilityRole="alert">{t("uncertainKey")}</Paragraph>}
   <Button disabled={busy} onPress={()=>void perform(reload,true)}>{t("loadKeys")}</Button>
   <Button disabled={busy||issuing||!!confirm||uncertain} onPress={()=>void perform(async()=>{
     const [s,g]=await Promise.all([api.listSenders(),api.listGroups()]);setSenders(s);setGroups(g);setChoices([]);setIssuing(true);
   },true)}>{t("newKey")}</Button>
   {uncertain&&loaded&&<Button disabled={busy} onPress={()=>setUncertain(false)}>{t("reviewedKeys")}</Button>}
   {issuing&&<YStack gap="$2">
     <Paragraph>{t("keyName")}</Paragraph><TextInput accessibilityLabel={t("keyName")} value={name} onChangeText={setName} editable={!busy} maxLength={80} autoCapitalize="none" autoCorrect={false} style={fieldStyle}/>
     {lifetime}
     <Paragraph>{t("grantHelp")}</Paragraph>
     <Paragraph>{t("senders")}</Paragraph>
     {senders.filter(s=>s.enabled).map(s=><Button key={s.id} disabled={busy} variant={selected("sender",s.id)?undefined:"outlined"} onPress={()=>toggle("sender",s.id,s.address)}>{s.address}{selected("sender",s.id)?" ✓":""}</Button>)}
     {senders.length===50&&<Button disabled={busy} onPress={()=>void perform(async()=>setSenders(await api.listSenders(senders[49].id)),true)}>{t("nextSenders")}</Button>}
     <Paragraph>{t("groups")}</Paragraph>
     {groups.filter(g=>g.enabled).map(g=><Button key={g.id} disabled={busy} variant={selected("group",g.id)?undefined:"outlined"} onPress={()=>toggle("group",g.id,g.name)}>{g.name}{selected("group",g.id)?" ✓":""}</Button>)}
     {groups.length===50&&<Button disabled={busy} onPress={()=>void perform(async()=>setGroups(await api.listGroups(groups[49].id)),true)}>{t("nextGroups")}</Button>}
     <Paragraph>{t("selectedGrants")}: {choices.length}</Paragraph>
     {choices.map(c=><Button key={c.grant.target+c.grant.targetId} disabled={busy} onPress={()=>toggle(c.grant.target,c.grant.targetId,c.label)}>{t("removeGrant")}: {t(c.grant.target==="sender"?"senderGrant":"groupGrant")} · {c.label}</Button>)}
     <Button disabled={busy||!api.validAdminName(name)||!api.validLifetime(days)||choices.length===0}
       onPress={()=>disclose(()=>api.issueKey(name,Number(days),choices.map(c=>c.grant)))}>{t("issueKey")}</Button>
     <Button disabled={busy} onPress={clearForm}>{t("cancel")}</Button>
   </YStack>}
   {loaded&&items.length===0&&<Paragraph>{t("noKeys")}</Paragraph>}
   {items.map(x=><YStack key={x.id} borderWidth={1} borderColor="$borderColor" borderRadius="$4" padding="$3" gap="$2">
     <Paragraph fontWeight="600">{x.name}</Paragraph>
     <CopyField language={language} label={t("keyId")} value={x.id}/>
     <Paragraph>{t(x.revokedAt?"revoked":Date.parse(x.expiresAt)<=Date.now()?"expired":"activeKey")}</Paragraph>
     <Paragraph>{t("expires")}: {new Date(x.expiresAt).toLocaleString(language)}</Paragraph>
     {x.replacedBy&&<Paragraph>{t("replacement")}: {x.replacedBy}</Paragraph>}
     {x.grants.map(g=><Paragraph key={g.target+g.targetId}>{g.action} · {t(g.target==="sender"?"senderGrant":"groupGrant")} · {g.targetId}</Paragraph>)}
     {!x.revokedAt&&(confirm?.id===x.id?<><Paragraph>{t(confirm.action==="rotate"?"rotateWarning":"revokeWarning")}</Paragraph>
       {confirm.action==="rotate"&&lifetime}
       <XStack flexWrap="wrap" gap="$2">
       {confirm.action==="rotate"?<Button disabled={busy||!api.validLifetime(days)} onPress={()=>disclose(()=>api.rotateKey(x,Number(days)))}>{t("confirmRotate")}</Button>:
       <Button disabled={busy} onPress={()=>void perform(async()=>{setConfirm(null);await api.revokeKey(x.id);await reload();},true)}>{t("confirmRevoke")}</Button>}
       <Button disabled={busy} onPress={clearForm}>{t("cancel")}</Button>
       </XStack></>:<XStack flexWrap="wrap" gap="$2">
       <Button disabled={busy||issuing||!!confirm} onPress={()=>setConfirm({id:x.id,action:"revoke"})}>{t("revoke")}</Button>
       {Date.parse(x.expiresAt)>Date.now()&&<Button disabled={busy||issuing||!!confirm||uncertain} onPress={()=>{setDays("30");setConfirm({id:x.id,action:"rotate"});}}>{t("rotateKey")}</Button>}
       </XStack>)}
   </YStack>)}
   {items.length===50&&<Button disabled={busy||issuing||!!confirm} onPress={()=>void perform(async()=>{setConfirm(null);setItems(await api.listKeys(items[49].id));},true)}>{t("nextPage")}</Button>}
 </YStack>;
}
