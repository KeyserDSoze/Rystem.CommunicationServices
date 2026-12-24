import React,{useEffect,useState} from "react";
import {Button,H2,Paragraph,YStack} from "tamagui";
import {AdminField} from "./AdminField";
import * as api from "./api";
import {Language,TextKey,translate} from "./i18n";
export function AccountPanel({language,dark,busy,perform,onChanged}:{
 language:Language;dark:boolean;busy:boolean;perform:(action:()=>Promise<void>,authenticated?:boolean)=>Promise<void>;onChanged:()=>void;
}){
 const [oldPassword,setOldPassword]=useState("");
 const [newPassword,setNewPassword]=useState("");
 const [confirmation,setConfirmation]=useState("");
 const t=(key:TextKey)=>translate(language,key);
 const clearPasswords=()=>{setOldPassword("");setNewPassword("");setConfirmation("");};
 useEffect(()=>{
   const hide=()=>{if(typeof document!=="undefined"&&document.visibilityState!=="visible")clearPasswords();};
   if(typeof document!=="undefined")document.addEventListener("visibilitychange",hide);
   return ()=>{if(typeof document!=="undefined")document.removeEventListener("visibilitychange",hide);};
 },[]);
 const change=()=>{
   const old=oldPassword,next=newPassword;clearPasswords();
   void perform(async()=>{await api.changePassword(old,next);onChanged();},true);
 };
 return <YStack gap="$3">
   <H2 size="$6">{t("accountTitle")}</H2>
   <Paragraph>{t("accountHelp")}</Paragraph>
   <AdminField label={t("oldPassword")} value={oldPassword} onChange={setOldPassword} dark={dark} busy={busy} maxLength={128} secret/>
   <AdminField label={t("newPassword")} value={newPassword} onChange={setNewPassword} dark={dark} busy={busy} maxLength={128} secret/>
   <AdminField label={t("confirmPassword")} value={confirmation} onChange={setConfirmation} dark={dark} busy={busy} maxLength={128} secret/>
   <Button disabled={busy||!oldPassword||!api.validReplacementPassword(newPassword)||newPassword===oldPassword||newPassword!==confirmation} onPress={change}>{t("change")}</Button>
 </YStack>;
}
