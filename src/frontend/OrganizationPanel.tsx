import React,{useEffect,useState} from "react";
import {Paragraph,YStack,XStack} from "tamagui";
import {Action,Card,Muted,Subtitle} from "./ui";
import {AdminField} from "./AdminField";
import {useAutoLoad} from "./useAutoLoad";
import * as api from "./api";
import {CopyField} from "./CopyField";
import {Language,translate} from "./i18n";
export function OrganizationPanel({session,language,dark,busy,perform}:{
 session:api.Session;language:Language;dark:boolean;busy:boolean;perform:(action:()=>Promise<void>,authenticated?:boolean)=>Promise<void>;
}){
 const [items,setItems]=useState<api.OrganizationStatus[]>([]);
 const [loaded,setLoaded]=useState(false);
 const [name,setName]=useState("");
 const [username,setUsername]=useState("");
 const [password,setPassword]=useState("");
 const [confirmPassword,setConfirmPassword]=useState("");
 const [created,setCreated]=useState<api.Organization|null>(null);
 const [review,setReview]=useState<api.OrganizationStatus|null>(null);
 const [uncertain,setUncertain]=useState(false);
 const t=(key:Parameters<typeof translate>[1])=>translate(language,key);
 const clearPasswords=()=>{setPassword("");setConfirmPassword("");};
 useEffect(()=>{
   const hide=()=>{if(typeof document!=="undefined"&&document.visibilityState!=="visible")clearPasswords();};
   if(typeof document!=="undefined")document.addEventListener("visibilitychange",hide);
   return ()=>{if(typeof document!=="undefined")document.removeEventListener("visibilitychange",hide);};
 },[]);
 const reload=async()=>{setReview(null);setLoaded(false);setItems([]);setItems(await api.listOrganizations());setLoaded(true);};
 useAutoLoad(busy,perform,reload);
 const create=()=>{
   const initialPassword=password;
   clearPasswords();
   void perform(async()=>{setCreated(null);setUncertain(true);setLoaded(false);setItems([]);
     const result=await api.createOrganization(name,username,initialPassword);
     setCreated(result);setName("");setUsername("");setUncertain(false);
   },true);
 };
 return <YStack gap="$3">
   <Action disabled={busy} onPress={()=>{clearPasswords();void perform(reload,true);}}>{t("loadOrganizations")}</Action>
   {uncertain&&<><Paragraph accessibilityRole="alert">{t("uncertainOrganization")}</Paragraph>
     {loaded&&<Action disabled={busy} onPress={()=>setUncertain(false)}>{t("reviewedOrganizations")}</Action>}</>}
   {created&&<Card><Paragraph>{t("organizationCreated")}: {created.name}</Paragraph>
     <CopyField language={language} label={t("newOrganizationId")} value={created.id}/><Paragraph>{t("deliverOrganization")}</Paragraph>
     <Action disabled={busy} onPress={()=>setCreated(null)}>{t("dismiss")}</Action></Card>}
   <Card>
   <Subtitle>{t("addOrganization")}</Subtitle>
   <AdminField label={t("organizationName")} value={name} onChange={setName} dark={dark} busy={busy} maxLength={120}/>
   <AdminField label={t("initialAdministrator")} value={username} onChange={setUsername} dark={dark} busy={busy} maxLength={64}/>
   <AdminField label={t("temporaryPassword")} value={password} onChange={setPassword} dark={dark} busy={busy} maxLength={128} secret/>
   <AdminField label={t("confirmTemporaryPassword")} value={confirmPassword} onChange={setConfirmPassword} dark={dark} busy={busy} maxLength={128} secret/>
   <Muted>{t("temporaryPasswordHelp")}</Muted>
   <Action kind="primary" disabled={busy||uncertain||!!review||!api.validOrganizationName(name)||!api.validUsername(username)||!api.validTemporaryPassword(password)||password!==confirmPassword} onPress={create}>{t("createOrganization")}</Action>
   </Card>
   {loaded&&items.length===0&&<Paragraph>{t("noOrganizations")}</Paragraph>}
   {items.map(x=><Card key={x.id}>
     <Paragraph fontWeight="600">{x.name}</Paragraph><CopyField language={language} label={t("organizationId")} value={x.id}/>
     <Paragraph>{t(x.active?"organizationActive":"organizationSuspended")}</Paragraph>
     {x.id===session.tenantId?<Paragraph>{t("protectedOrganization")}</Paragraph>:
       review?.id===x.id?<><Paragraph>{t(x.active?"suspendWarning":"reactivateWarning")}</Paragraph><XStack flexWrap="wrap" gap="$2">
         <Action kind="danger" disabled={busy} onPress={()=>void perform(async()=>{setReview(null);setItems([]);setLoaded(false);await api.setOrganizationActive(x.id,!x.active);await reload();},true)}>{t(x.active?"confirmSuspend":"confirmReactivate")}</Action>
         <Action kind="quiet" disabled={busy} onPress={()=>setReview(null)}>{t("cancel")}</Action></XStack></>:
       <Action kind="danger" disabled={busy||!!review} onPress={()=>{clearPasswords();setReview(x);}}>{t(x.active?"suspendOrganization":"reactivateOrganization")}</Action>}
   </Card>)}
   {items.length===50&&<Action disabled={busy||!!review} onPress={()=>void perform(async()=>{setItems(await api.listOrganizations(items[49].id));},true)}>{t("nextPage")}</Action>}
 </YStack>;
}
