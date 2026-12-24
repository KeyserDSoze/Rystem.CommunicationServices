import React,{useState} from "react";
import {Paragraph,YStack,XStack} from "tamagui";
import {Action,Card} from "./ui";
import {useAutoLoad} from "./useAutoLoad";
import * as api from "./api";
import {CopyField} from "./CopyField";
import {Language,TextKey,translate} from "./i18n";
const labels:Record<api.DkimStatus,TextKey>={pending:"dkimPending",active:"dkimActive",retiring:"dkimRetiring",revoked:"revoked"};
type Review={kind:"activate"|"revoke";key:api.DkimKey;expectedActiveKeyId:string|null};
export function DkimPanel({domain,language,busy,perform}:{
 domain:api.Domain;language:Language;busy:boolean;perform:(action:()=>Promise<void>,authenticated?:boolean)=>Promise<void>;
}){
 const [keys,setKeys]=useState<api.DkimKey[]|null>(null);
 const [unavailable,setUnavailable]=useState(false);
 const [review,setReview]=useState<Review|null>(null);
 const [uncertain,setUncertain]=useState(false);
 const t=(key:TextKey)=>translate(language,key);
 const load=async()=>{setKeys(null);setReview(null);setUnavailable(false);
   try{setKeys(await api.listDkimKeys(domain));}
   catch(e){if(e instanceof api.ApiFailure&&e.status===404){setUnavailable(true);return;}throw e;}
 };
 useAutoLoad(busy,perform,load);
 const mutate=(action:()=>Promise<unknown>)=>void perform(async()=>{setKeys(null);setReview(null);setUncertain(true);await action();await load();setUncertain(false);},true);
 const ready=domain.claimed&&domain.enabled&&domain.verified;
 const active=keys?.find(x=>x.status==="active")??null;
 return <YStack gap="$2">
   <Paragraph fontSize={14} fontWeight="700">{t("dkimKeys")}</Paragraph>
   <Action disabled={busy} onPress={()=>void perform(load,true)}>{t("loadDkim")}</Action>
   {unavailable&&<Paragraph>{t("dkimUnavailable")}</Paragraph>}
   {uncertain&&<><Paragraph accessibilityRole="alert">{t("dkimUncertain")}</Paragraph>{keys&&<Action disabled={busy} onPress={()=>setUncertain(false)}>{t("reviewDkim")}</Action>}</>}
   {keys&&<>
     <Paragraph>{t("dkimStatusOnly")}</Paragraph>
     <Action kind="primary" disabled={busy||!ready||uncertain||!!review||keys.length>=4} onPress={()=>mutate(()=>api.createDkimKey(domain))}>{t("createDkim")}</Action>
     {keys.length===0&&<Paragraph>{t("noDkim")}</Paragraph>}
     {keys.map(key=>{
       const fresh=key.publicationVerified&&!!key.publicationVerifiedUntil&&Date.parse(key.publicationVerifiedUntil)>Date.now();
       return <Card key={key.id} padding="$3" gap="$2">
         <Paragraph fontWeight="600">{key.selector} · {t(labels[key.status])}</Paragraph>
         <Paragraph>{t(fresh?"dkimPublicationVerified":"dkimPublicationUnverified")}</Paragraph>
         {fresh&&key.publicationVerifiedUntil&&<Paragraph>{t("dkimVerifiedUntil")}: {new Date(key.publicationVerifiedUntil).toLocaleString(language)}</Paragraph>}
         {key.status!=="revoked"&&<><Paragraph>{t("dkimTxtHelp")}</Paragraph><CopyField language={language} label={t("dkimTxtName")} value={key.txtName} block/>
           <CopyField language={language} label={t("dkimTxtValue")} value={key.txtValue} block/>
           <Paragraph>{t("dkimSegments")}: {key.txtSegments.length}</Paragraph>
           {key.txtSegments.map((segment,i)=><Paragraph key={i} selectable fontSize={12} lineHeight={18} style={{wordBreak:"break-all",fontFamily:"monospace"}}>{i+1}: {segment}</Paragraph>)}</>}
         {key.status==="retiring"&&<Paragraph>{t("retainDkimTxt")}</Paragraph>}
         {review?.key.id===key.id?<><Paragraph>{t(review.kind==="revoke"?"dkimRevokeWarning":review.expectedActiveKeyId?"dkimRotateWarning":"dkimActivateWarning")}</Paragraph>
           {review.kind==="activate"&&review.expectedActiveKeyId&&<Paragraph selectable>{t("dkimExpectedActive")}: {review.expectedActiveKeyId}</Paragraph>}
           <XStack flexWrap="wrap" gap="$2"><Action kind="danger" disabled={busy||review.kind==="activate"&&(!fresh||!ready)} onPress={()=>mutate(()=>review.kind==="activate"?api.activateDkimKey(domain,review.key,review.expectedActiveKeyId):api.revokeDkimKey(domain,review.key))}>{t(review.kind==="activate"?"confirmDkimActivate":"confirmDkimRevoke")}</Action>
           <Action kind="quiet" disabled={busy} onPress={()=>setReview(null)}>{t("cancel")}</Action></XStack></>:
           <XStack flexWrap="wrap" gap="$2">
             {(key.status==="pending"||key.status==="active")&&<Action disabled={busy||!ready||uncertain||!!review} onPress={()=>mutate(()=>api.verifyDkimKey(domain,key))}>{t("verifyDkim")}</Action>}
             {key.status==="pending"&&<Action kind="primary" disabled={busy||!ready||!fresh||uncertain||!!review} onPress={()=>setReview({kind:"activate",key,expectedActiveKeyId:active?.id??null})}>{t(active?"rotateDkim":"activateDkim")}</Action>}
             {key.status!=="revoked"&&<Action kind="danger" disabled={busy||uncertain||!!review} onPress={()=>setReview({kind:"revoke",key,expectedActiveKeyId:null})}>{t("revokeDkim")}</Action>}
           </XStack>}
       </Card>;
     })}
   </>}
 </YStack>;
}
