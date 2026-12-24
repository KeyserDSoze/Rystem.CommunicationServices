import React,{useEffect,useState} from "react";
import qrcode from "qrcode-generator";
import {Paragraph,XStack,YStack} from "tamagui";
import {Action} from "./ui";
import {AdminField} from "./AdminField";
import * as api from "./api";
import {CopyField} from "./CopyField";
import {Language,TextKey,translate} from "./i18n";

// Drawn here, so the key never leaves the page and the edge policy needs no extra source.
function QrCode({value,label}:{value:string;label:string}){
 const code=qrcode(0,"M");code.addData(value);code.make();
 const count=code.getModuleCount(),size=count+8;
 let path="";
 for(let row=0;row<count;row++)for(let column=0;column<count;column++)if(code.isDark(row,column))path+=`M${column+4} ${row+4}h1v1h-1z`;
 // Dark on white with a quiet zone in either theme, as scanners expect.
 return <svg role="img" aria-label={label} viewBox={`0 0 ${size} ${size}`} width={232} height={232} shapeRendering="crispEdges">
   <rect width={size} height={size} fill="#ffffff"/><path d={path} fill="#000000"/>
 </svg>;
}

export function SecondFactorSetup({language,dark,busy,perform,initial=null,onConfirmed}:{
 language:Language;dark:boolean;busy:boolean;perform:(action:()=>Promise<void>,authenticated?:boolean)=>Promise<void>;
 initial?:api.SecondFactorKey|null;onConfirmed:(codes:string[])=>void;
}){
 const [key,setKey]=useState(initial);
 const [code,setCode]=useState("");
 const t=(name:TextKey)=>translate(language,name);
 const show=()=>void perform(async()=>{
   const result=await api.startSecondFactor();
   if(typeof document==="undefined"||document.visibilityState==="visible")setKey(result);
 },true);
 const confirm=()=>{
   const value=code.trim();setCode("");
   if(value)void perform(async()=>onConfirmed(await api.confirmSecondFactor(value)),true);
 };
 return <YStack gap="$3">
   {key?<YStack gap="$3">
     <Paragraph>{t("setupKeyHelp")}</Paragraph>
     <QrCode value={key.uri} label={t("qrLabel")}/>
     <CopyField language={language} label={t("setupKey")} value={key.secret} display={key.secret.replace(/(.{4})(?!$)/g,"$1 ")}/>
   </YStack>:<Action kind="primary" disabled={busy} onPress={show}>{t("showSetupKey")}</Action>}
   {!key&&<Paragraph>{t("setupAgain")}</Paragraph>}
   <AdminField label={t("appCode")} value={code} onChange={setCode} dark={dark} busy={busy} maxLength={16} onSubmit={confirm}/>
   <Action kind="primary" disabled={busy||!code.trim()} onPress={confirm}>{t("confirmCode")}</Action>
 </YStack>;
}

export function RecoveryCodes({language,codes,onSaved}:{language:Language;codes:string[];onSaved:()=>void}){
 const [copied,setCopied]=useState<boolean|null>(null);
 useEffect(()=>{
   if(!copied)return;
   const timer=setTimeout(()=>setCopied(null),2000);
   return ()=>clearTimeout(timer);
 },[copied]);
 const t=(name:TextKey)=>translate(language,name);
 const copy=async()=>{
   try{await navigator.clipboard.writeText(codes.join("\n"));setCopied(true);}
   catch{setCopied(false);}
 };
 return <YStack gap="$3">
   <Paragraph fontWeight="600">{t("recoveryTitle")}</Paragraph>
   <Paragraph>{t("recoveryHelp")}</Paragraph>
   <XStack flexWrap="wrap" gap="$3">{codes.map(value=><Paragraph key={value} selectable fontFamily="$mono">{value}</Paragraph>)}</XStack>
   <Action onPress={()=>void copy()}>{t(copied?"copied":"copyAllCodes")}</Action>
   {copied===false&&<Paragraph accessibilityRole="alert">{t("copyUnavailable")}</Paragraph>}
   <Action kind="primary" onPress={onSaved}>{t("savedCodes")}</Action>
 </YStack>;
}
