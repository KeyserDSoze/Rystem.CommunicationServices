import React,{useEffect,useState} from "react";
import {Paragraph,YStack} from "tamagui";
import {Action,Actions,Card,Muted,Subtitle} from "./ui";
import {AdminField} from "./AdminField";
import {useAutoLoad} from "./useAutoLoad";
import * as api from "./api";
import {Language,TextKey,translate} from "./i18n";
import {RecoveryCodes,SecondFactorSetup} from "./MfaPanels";
export function AccountPanel({external,language,dark,busy,perform,onChanged,onFactorConfirmed}:{
 /** An account of Microsoft has no password: a code alone confirms. */ external:boolean;
 language:Language;dark:boolean;busy:boolean;perform:(action:()=>Promise<void>,authenticated?:boolean)=>Promise<void>;onChanged:()=>void;
 onFactorConfirmed:(codes:string[])=>void;
}){
 const [oldPassword,setOldPassword]=useState("");
 const [newPassword,setNewPassword]=useState("");
 const [confirmation,setConfirmation]=useState("");
 const [remaining,setRemaining]=useState<number|null>(null);
 const [enrolled,setEnrolled]=useState<boolean|null>(null);
 const [action,setAction]=useState<"replace"|"codes"|null>(null);
 const [password,setPassword]=useState("");
 const [code,setCode]=useState("");
 const [key,setKey]=useState<api.SecondFactorKey|null>(null);
 const [codes,setCodes]=useState<string[]|null>(null);
 const t=(key:TextKey)=>translate(language,key);
 const clearPasswords=()=>{setOldPassword("");setNewPassword("");setConfirmation("");setPassword("");setCode("");};
 useEffect(()=>{
   const hide=()=>{if(typeof document!=="undefined"&&document.visibilityState!=="visible")clearPasswords();};
   if(typeof document!=="undefined")document.addEventListener("visibilitychange",hide);
   return ()=>{if(typeof document!=="undefined")document.removeEventListener("visibilitychange",hide);};
 },[]);
 const status=async()=>{const found=await api.secondFactorStatus();setEnrolled(found.enrolled);setRemaining(found.recoveryCodesRemaining);};
 useAutoLoad(busy,perform,status);
 const change=()=>{
   const old=oldPassword,next=newPassword;clearPasswords();
   void perform(async()=>{await api.changePassword(old,next);onChanged();},true);
 };
 const open=(next:"replace"|"codes")=>{clearPasswords();setKey(null);setAction(next);};
 const close=()=>{clearPasswords();setKey(null);setAction(null);};
 // An account of Microsoft may have no authenticator here: the first one needs no confirmation.
 const add=()=>{clearPasswords();void perform(async()=>{const found=await api.startSecondFactor();setKey(found);setAction("replace");},true);};
 const submit=()=>{
   const secret=external?undefined:password,factor=code.trim(),chosen=action;clearPasswords();
   void perform(async()=>{
     if(chosen==="replace"){setKey(await api.startSecondFactor(secret,factor));return;}
     const result=await api.newRecoveryCodes(secret,factor);
     setCodes(result);setAction(null);setRemaining(null);
   },true);
 };
 if(codes)return <RecoveryCodes language={language} codes={codes} onSaved={()=>setCodes(null)}/>;
 return <YStack gap="$3">
   {external?<Card><Paragraph>{t("entraAccountHelp")}</Paragraph></Card>:<Card>
   <Subtitle>{t("accountTitle")}</Subtitle>
   <Muted>{t("accountHelp")}</Muted>
   <AdminField label={t("oldPassword")} value={oldPassword} onChange={setOldPassword} dark={dark} busy={busy} maxLength={128} secret/>
   <AdminField label={t("newPassword")} value={newPassword} onChange={setNewPassword} dark={dark} busy={busy} maxLength={128} secret/>
   <AdminField label={t("confirmPassword")} value={confirmation} onChange={setConfirmation} dark={dark} busy={busy} maxLength={128} secret/>
   <Action kind="primary" disabled={busy||!oldPassword||!api.validReplacementPassword(newPassword)||newPassword===oldPassword||newPassword!==confirmation} onPress={change}>{t("change")}</Action>
   </Card>}
   <Card>
   <Subtitle>{t("secondFactorTitle")}</Subtitle>
   <Muted>{t(external?"entraFactorMicrosoft":"factorHelp")}</Muted>
   <Action disabled={busy} onPress={()=>void perform(status,true)}>{t("loadFactor")}</Action>
   {remaining!==null&&!(external&&enrolled===false)&&<Paragraph>{t("codesRemaining")}: {remaining}</Paragraph>}
   {!action&&external&&enrolled===false&&<Action disabled={busy} onPress={add}>{t("addAuthenticator")}</Action>}
   {!action&&(!external||enrolled===true)&&<Actions><Action disabled={busy} onPress={()=>open("replace")}>{t("replaceFactor")}</Action>
     <Action disabled={busy} onPress={()=>open("codes")}>{t("newRecoveryCodes")}</Action></Actions>}
   {action&&<YStack gap="$3">
     <Paragraph accessibilityRole="alert">{t(action==="replace"?"replaceWarning":"newCodesWarning")}</Paragraph>
     {key?<SecondFactorSetup language={language} dark={dark} busy={busy} perform={perform} initial={key} onConfirmed={onFactorConfirmed}/>:<>
       {!external&&<AdminField label={t("passwordToConfirm")} value={password} onChange={setPassword} dark={dark} busy={busy} maxLength={128} secret/>}
       <AdminField label={t("codeToConfirm")} value={code} onChange={setCode} dark={dark} busy={busy} maxLength={40}/>
       <Action kind="primary" disabled={busy||!external&&!password||!code.trim()} onPress={submit}>{t(action==="replace"?"continueAction":"createCodes")}</Action></>}
     <Action kind="quiet" disabled={busy} onPress={close}>{t("cancel")}</Action>
   </YStack>}
   </Card>
 </YStack>;
}
