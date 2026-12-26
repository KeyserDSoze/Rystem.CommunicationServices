import React,{useEffect,useState} from "react";
import {Paragraph,YStack,XStack} from "tamagui";
import {Action,Card,Muted,Subtitle} from "./ui";
import {AdminField} from "./AdminField";
import {useAutoLoad} from "./useAutoLoad";
import * as api from "./api";
import {Language,translate} from "./i18n";
export function MembershipPanel({session,language,dark,busy,perform,onSelfDisabled}:{
 session:api.Session;language:Language;dark:boolean;busy:boolean;perform:(action:()=>Promise<void>,authenticated?:boolean)=>Promise<void>;onSelfDisabled:()=>void;
}){
 const [org,setOrg]=useState<api.Organization|null>(null);
 const [name,setName]=useState("");
 const [members,setMembers]=useState<api.Administrator[]|null>(null);
 const [username,setUsername]=useState("");
 const [password,setPassword]=useState("");
 const [confirmation,setConfirmation]=useState("");
 const [review,setReview]=useState<api.Administrator|null>(null);
 const [reset,setReset]=useState<api.Administrator|null>(null);
 const [temporary,setTemporary]=useState("");
 const [repeated,setRepeated]=useState("");
 const [actorCode,setActorCode]=useState("");
 const [resetDone,setResetDone]=useState<api.Administrator|null>(null);
 const [uncertain,setUncertain]=useState(false);
 const [created,setCreated]=useState<string|null>(null);
 const [objectId,setObjectId]=useState("");
 const [label,setLabel]=useState("");
 const [added,setAdded]=useState<string|null>(null);
 const [visible,setVisible]=useState(50);
 const t=(key:Parameters<typeof translate>[1])=>translate(language,key);
 const clearPasswords=()=>{setPassword("");setConfirmation("");setTemporary("");setRepeated("");setActorCode("");};
 const addColleague=()=>{
   void perform(async()=>{setMembers(null);setAdded(null);
     try{
       const x=await api.addEntraAdministrator(session.tenantId,objectId,label);
       setAdded(x.username);setObjectId("");setLabel("");
     }finally{await loadMembers();}
   },true);
 };
 // Only a server that requires no second factor signs in without one.
 const needsCode=session.mfaVerified!==false;
 useEffect(()=>{
   const hide=()=>{if(typeof document!=="undefined"&&document.visibilityState!=="visible")clearPasswords();};
   if(typeof document!=="undefined")document.addEventListener("visibilitychange",hide);
   return ()=>{if(typeof document!=="undefined")document.removeEventListener("visibilitychange",hide);};
 },[]);
 const loadOrg=async()=>{setOrg(null);const x=await api.readOrganization(session.tenantId);setOrg(x);setName(x.name);};
 const loadMembers=async()=>{setReview(null);setReset(null);setMembers(null);setVisible(50);setMembers(await api.listAdministrators(session.tenantId));};
 useAutoLoad(busy,perform,async()=>{await loadMembers();await loadOrg();});
 const create=()=>{
   const initialPassword=password;clearPasswords();
   void perform(async()=>{setMembers(null);setCreated(null);setUncertain(true);
     const x=await api.createAdministrator(session.tenantId,username,initialPassword);
     setCreated(x.username);setUsername("");setUncertain(false);
     await loadMembers();
   },true);
 };
 const confirmReset=(target:api.Administrator)=>{
   const temporaryPassword=target.entra?null:temporary,code=actorCode.trim();clearPasswords();
   void perform(async()=>{setReset(null);setMembers(null);
     await api.resetAdministratorPassword(target.id,temporaryPassword,code||undefined);
     setResetDone(target);
     await loadMembers();
   },true);
 };
 const active=members?.filter(x=>x.enabled).length??0;
 return <YStack gap="$3">
   <Action disabled={busy} onPress={()=>{clearPasswords();void perform(loadMembers,true);}}>{t("loadAdministrators")}</Action>
   {uncertain&&<><Paragraph accessibilityRole="alert">{t("uncertainAdministrator")}</Paragraph>{members&&<Action disabled={busy} onPress={()=>setUncertain(false)}>{t("reviewedAdministrators")}</Action>}</>}
   {created&&<><Paragraph>{t("administratorCreated")}: {created}</Paragraph><Paragraph>{t("deliverOrganization")}</Paragraph><Action disabled={busy} onPress={()=>setCreated(null)}>{t("dismiss")}</Action></>}
   <Card>
   <Subtitle>{t("addAdministrator")}</Subtitle>
   <AdminField label={t("administratorUsername")} value={username} onChange={setUsername} dark={dark} busy={busy} maxLength={64}/>
   <AdminField label={t("temporaryPassword")} value={password} onChange={setPassword} dark={dark} busy={busy} maxLength={128} secret/>
   <AdminField label={t("confirmTemporaryPassword")} value={confirmation} onChange={setConfirmation} dark={dark} busy={busy} maxLength={128} secret/>
   <Muted>{t("temporaryPasswordHelp")}</Muted>
   <Action kind="primary" disabled={busy||uncertain||!!review||!api.validUsername(username)||!api.validTemporaryPassword(password)||password!==confirmation} onPress={create}>{t("createAdministrator")}</Action>
   </Card>
   {session.marketplace?.subscription&&<Card>
   <Subtitle>{t("addColleagueTitle")}</Subtitle>
   <Muted>{t("addColleagueHelp")}</Muted>
   <AdminField label={t("colleagueObjectId")} value={objectId} onChange={setObjectId} dark={dark} busy={busy} maxLength={36}/>
   <AdminField label={t("colleagueLabel")} value={label} onChange={setLabel} dark={dark} busy={busy} maxLength={320}/>
   <Action kind="primary" disabled={busy||!!review||!api.validObjectId(objectId)} onPress={addColleague}>{t("addColleague")}</Action>
   {added&&<Paragraph accessibilityRole="alert">{t("colleagueAdded")}: {added}</Paragraph>}
   </Card>}
   {members&&members.length===0&&<Paragraph>{t("noAdministrators")}</Paragraph>}
   {resetDone&&<Paragraph accessibilityRole="alert">{t(resetDone.entra?"factorResetDone":"passwordResetDone")}: {resetDone.username}</Paragraph>}
   {session.provider==="entra"&&<Muted>{t("resetNeedsApp")}</Muted>}
   {members?.slice(0,visible).map(x=><Card key={x.id}>
     <Paragraph fontWeight="600">{x.username}{x.id===session.id?" ("+t("you")+")":""}</Paragraph>
     <Paragraph>{t(x.enabled?"enabled":"disabled")} · {t(x.entra?"signsInMicrosoft":x.mustChangePassword?"passwordPending":"passwordReady")}</Paragraph>
     {x.isPlatformAdministrator||x.enabled&&active<=1?<Paragraph>{t("protectedAdministrator")}</Paragraph>:
       review?.id===x.id?<><Paragraph>{t(x.enabled?"disableAdminWarning":"enableAdminWarning")}</Paragraph>
         {x.id===session.id&&x.enabled&&<Paragraph>{t("selfDisableWarning")}</Paragraph>}
         <XStack flexWrap="wrap" gap="$2"><Action kind="danger" disabled={busy} onPress={()=>void perform(async()=>{
           setReview(null);setMembers(null);await api.setAdministratorEnabled(x.id,!x.enabled);
           if(x.id===session.id&&x.enabled){onSelfDisabled();return;}
           await loadMembers();
         },true)}>{t(x.enabled?"confirmDisableAdmin":"confirmEnableAdmin")}</Action><Action kind="quiet" disabled={busy} onPress={()=>setReview(null)}>{t("cancel")}</Action></XStack></>:
         <Action kind="danger" disabled={busy||!!review||!!reset} onPress={()=>{clearPasswords();setReview(x);}}>{t(x.enabled?"disableAdministrator":"enableAdministrator")}</Action>}
     {x.id!==session.id&&!x.isPlatformAdministrator&&(reset?.id===x.id?<>
       <Paragraph>{t(x.entra?"resetFactorWarning":"resetWarning")}</Paragraph>
       {!x.entra&&<><AdminField label={t("newTemporaryPassword")} value={temporary} onChange={setTemporary} dark={dark} busy={busy} maxLength={128} secret/>
       <AdminField label={t("confirmNewTemporaryPassword")} value={repeated} onChange={setRepeated} dark={dark} busy={busy} maxLength={128} secret/></>}
       {needsCode&&<AdminField label={t("actorCode")} value={actorCode} onChange={setActorCode} dark={dark} busy={busy} maxLength={40}/>}
       <XStack flexWrap="wrap" gap="$2"><Action kind="primary" disabled={busy||!x.entra&&(!api.validTemporaryPassword(temporary)||temporary!==repeated)||needsCode&&!actorCode.trim()} onPress={()=>confirmReset(x)}>{t(x.entra?"confirmFactorReset":"confirmPasswordReset")}</Action><Action kind="quiet" disabled={busy} onPress={()=>{clearPasswords();setReset(null);}}>{t("cancel")}</Action></XStack></>:
       <Action disabled={busy||!!review||!!reset} onPress={()=>{clearPasswords();setResetDone(null);setReset(x);}}>{t(x.entra?"resetFactor":"resetPassword")}</Action>)}
   </Card>)}
   {members&&members.length>visible&&<Action disabled={busy||!!review||!!reset} onPress={()=>setVisible(v=>v+50)}>{t("nextPage")}</Action>}
   <Subtitle>{t("organizationSettings")}</Subtitle>
   <Action disabled={busy} onPress={()=>{clearPasswords();void perform(loadOrg,true);}}>{t("loadOrganization")}</Action>
   {org&&<><Paragraph selectable>{org.id}</Paragraph><Paragraph>{t("currentOrganizationName")}: {org.name}</Paragraph>
     <AdminField label={t("organizationName")} value={name} onChange={setName} dark={dark} busy={busy} maxLength={120}/>
     <Action kind="primary" disabled={busy||!api.validOrganizationName(name)||name.trim()===org.name}
       onPress={()=>void perform(async()=>{setOrg(null);await api.renameOrganization(name);await loadOrg();},true)}>{t("renameOrganization")}</Action></>}
 </YStack>;
}
