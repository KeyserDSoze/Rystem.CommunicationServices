import React,{useEffect,useState} from "react";
import {Button,H2,Paragraph,YStack,XStack} from "tamagui";
import {AdminField} from "./AdminField";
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
 const create=()=>{
   const initialPassword=password;
   clearPasswords();
   void perform(async()=>{setCreated(null);setUncertain(true);setLoaded(false);setItems([]);
     const result=await api.createOrganization(name,username,initialPassword);
     setCreated(result);setName("");setUsername("");setUncertain(false);
   },true);
 };
 return <YStack gap="$3">
   <H2 size="$6">{t("organizations")}</H2>
   <Button disabled={busy} onPress={()=>{clearPasswords();void perform(reload,true);}}>{t("loadOrganizations")}</Button>
   {uncertain&&<><Paragraph accessibilityRole="alert">{t("uncertainOrganization")}</Paragraph>
     {loaded&&<Button disabled={busy} onPress={()=>setUncertain(false)}>{t("reviewedOrganizations")}</Button>}</>}
   {created&&<YStack gap="$2"><Paragraph>{t("organizationCreated")}: {created.name}</Paragraph>
     <CopyField language={language} label={t("newOrganizationId")} value={created.id}/><Paragraph>{t("deliverOrganization")}</Paragraph>
     <Button disabled={busy} onPress={()=>setCreated(null)}>{t("dismiss")}</Button></YStack>}
   <AdminField label={t("organizationName")} value={name} onChange={setName} dark={dark} busy={busy} maxLength={120}/>
   <AdminField label={t("initialAdministrator")} value={username} onChange={setUsername} dark={dark} busy={busy} maxLength={64}/>
   <AdminField label={t("temporaryPassword")} value={password} onChange={setPassword} dark={dark} busy={busy} maxLength={128} secret/>
   <AdminField label={t("confirmTemporaryPassword")} value={confirmPassword} onChange={setConfirmPassword} dark={dark} busy={busy} maxLength={128} secret/>
   <Paragraph>{t("temporaryPasswordHelp")}</Paragraph>
   <Button disabled={busy||uncertain||!!review||!api.validOrganizationName(name)||!api.validUsername(username)||!api.validTemporaryPassword(password)||password!==confirmPassword} onPress={create}>{t("createOrganization")}</Button>
   {loaded&&items.length===0&&<Paragraph>{t("noOrganizations")}</Paragraph>}
   {items.map(x=><YStack key={x.id} borderWidth={1} borderColor="$borderColor" padding="$3" borderRadius="$4" gap="$2">
     <Paragraph fontWeight="600">{x.name}</Paragraph><CopyField language={language} label={t("organizationId")} value={x.id}/>
     <Paragraph>{t(x.active?"organizationActive":"organizationSuspended")}</Paragraph>
     {x.id===session.tenantId?<Paragraph>{t("protectedOrganization")}</Paragraph>:
       review?.id===x.id?<><Paragraph>{t(x.active?"suspendWarning":"reactivateWarning")}</Paragraph><XStack flexWrap="wrap" gap="$2">
         <Button disabled={busy} onPress={()=>void perform(async()=>{setReview(null);setItems([]);setLoaded(false);await api.setOrganizationActive(x.id,!x.active);await reload();},true)}>{t(x.active?"confirmSuspend":"confirmReactivate")}</Button>
         <Button disabled={busy} onPress={()=>setReview(null)}>{t("cancel")}</Button></XStack></>:
       <Button disabled={busy||!!review} onPress={()=>{clearPasswords();setReview(x);}}>{t(x.active?"suspendOrganization":"reactivateOrganization")}</Button>}
   </YStack>)}
   {items.length===50&&<Button disabled={busy||!!review} onPress={()=>void perform(async()=>{setItems(await api.listOrganizations(items[49].id));},true)}>{t("nextPage")}</Button>}
 </YStack>;
}
