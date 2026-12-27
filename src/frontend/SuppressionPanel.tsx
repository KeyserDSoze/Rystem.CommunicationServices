import React,{useState} from "react";
import {AdminField} from "./AdminField";
import {Paragraph,YStack,XStack} from "tamagui";
import {Action,Card,Subtitle} from "./ui";
import {useAutoLoad} from "./useAutoLoad";
import * as api from "./api";
import {Language,translate} from "./i18n";

export function SuppressionPanel({language,dark,busy,perform}:{
 language:Language;dark:boolean;busy:boolean;perform:(action:()=>Promise<void>,authenticated?:boolean)=>Promise<void>;
}){
 const [page,setPage]=useState<api.SuppressionPage|null>(null);
 const [hold,setHold]=useState<api.BounceHold|null>(null);
 const [loaded,setLoaded]=useState(false);
 const [address,setAddress]=useState("");
 const [release,setRelease]=useState<api.Suppression|null>(null);
 const [reason,setReason]=useState<api.ReleaseReason|null>(null);
 const [confirmHold,setConfirmHold]=useState(false);
 const [left,setLeft]=useState<api.UnsubscribePage|null>(null);
 const [removal,setRemoval]=useState<api.Unsubscription|null>(null);
 const t=(key:Parameters<typeof translate>[1])=>translate(language,key);
 const clearReview=()=>{setRelease(null);setReason(null);setConfirmHold(false);setRemoval(null);};
 const reload=async()=>{clearReview();setPage(null);setHold(null);setLeft(null);setLoaded(false);
   const p=await api.listSuppressions();const h=await api.readHold();setPage(p);setHold(h);
   setLeft(await api.listUnsubscribes());setLoaded(true);};
 useAutoLoad(busy,perform,reload);
 const mutate=(action:()=>Promise<void>)=>void perform(async()=>{clearReview();setPage(null);setHold(null);setLeft(null);setLoaded(false);await action();await reload();},true);
 return <YStack gap="$3">
   <Action disabled={busy} onPress={()=>void perform(reload,true)}>{t("loadSuppressions")}</Action>
   {loaded&&<>
     <Paragraph>{t("holdStatus")}: {t(hold?"held":"notHeld")}</Paragraph>
     {hold&&<Card>
       <Paragraph>{t("holdRemaining")}: {hold.remaining}</Paragraph>
       <Paragraph>{t(hold.evidenceComplete?"completeEvidence":"incompleteEvidence")}</Paragraph>
       {confirmHold?<><Paragraph>{t("reconcileWarning")}</Paragraph>
         <Action kind="primary" disabled={busy} onPress={()=>mutate(()=>api.reconcileHold(hold.revision))}>{t("confirmReconcile")}</Action>
         <Action kind="quiet" disabled={busy} onPress={clearReview}>{t("cancel")}</Action>
       </>:<Action disabled={busy||!!release} onPress={()=>setConfirmHold(true)}>{t("reconcileHold")}</Action>}
     </Card>}
     <Card>
       <Subtitle>{t("addSuppressionTitle")}</Subtitle>
       <AdminField label={t("suppressAddress")} value={address} onChange={setAddress} dark={dark} busy={busy} maxLength={254} keyboardType="email-address"/>
       <Action kind="primary" disabled={busy||!address.trim()||!!release||confirmHold} onPress={()=>mutate(async()=>{await api.addSuppression(address.trim());setAddress("");})}>{t("addSuppression")}</Action>
     </Card>
     {page?.entries.length===0&&<Paragraph>{t("noSuppressions")}</Paragraph>}
     {page?.entries.map(x=><Card key={x.revision}>
       <Paragraph>{x.address}</Paragraph>
       <Paragraph>{t(x.source==="manual"?"manualSuppression":x.source==="complaint"?"complaintSuppression":"hardBounceSuppression")} · {new Date(x.createdAt).toLocaleDateString(language)}</Paragraph>
       {x.source==="complaint"?<Paragraph>{t("complaintSuppressionHelp")}</Paragraph>:x.source==="manual"&&x.canRelease?(release?.revision===x.revision?<><Paragraph>{t("releaseWarning")}</Paragraph>
         <Action disabled={busy} pressed={reason==="confirmed_error"} onPress={()=>setReason("confirmed_error")}>{t("confirmedError")}{reason==="confirmed_error"?" ✓":""}</Action>
         <Action disabled={busy} pressed={reason==="confirmed_reconsent"} onPress={()=>setReason("confirmed_reconsent")}>{t("confirmedReconsent")}{reason==="confirmed_reconsent"?" ✓":""}</Action>
         <XStack flexWrap="wrap" gap="$2"><Action kind="primary" disabled={busy||!reason} onPress={()=>{if(reason)mutate(()=>api.releaseSuppression(x,reason));}}>{t("confirmRelease")}</Action>
         <Action kind="quiet" disabled={busy} onPress={clearReview}>{t("cancel")}</Action></XStack>
       </>:<Action disabled={busy||!!release||confirmHold} onPress={()=>{clearReview();setRelease(x);}}>{t("releaseSuppression")}</Action>):<Paragraph>{t("protectedSuppression")}</Paragraph>}
     </Card>)}
     {page?.nextAfter&&<Action disabled={busy||!!release||confirmHold} onPress={()=>void perform(async()=>{clearReview();setPage(await api.listSuppressions(page.nextAfter));},true)}>{t("nextPage")}</Action>}
     <YStack gap="$3" testID="unsubscribed">
       <Subtitle>{t("unsubscribedTitle")}</Subtitle>
       <Paragraph>{t("unsubscribedHelp")}</Paragraph>
       {left?.entries.length===0&&<Paragraph>{t("noUnsubscribes")}</Paragraph>}
       {left?.entries.map(x=><Card key={x.senderAddress+" "+x.address}>
         <Paragraph>{x.address}</Paragraph>
         <Paragraph>{t("unsubscribedSender")}: {x.senderAddress} · {new Date(x.createdAt).toLocaleDateString(language)}</Paragraph>
         {removal===x?<><Paragraph>{t("removeUnsubscribeWarning")}</Paragraph>
           <XStack flexWrap="wrap" gap="$2"><Action kind="primary" disabled={busy} onPress={()=>mutate(()=>api.removeUnsubscribe(x))}>{t("confirmRemoveUnsubscribe")}</Action>
           <Action kind="quiet" disabled={busy} onPress={clearReview}>{t("cancel")}</Action></XStack>
         </>:<Action disabled={busy||!!removal||!!release||confirmHold} onPress={()=>{clearReview();setRemoval(x);}}>{t("removeUnsubscribe")}</Action>}
       </Card>)}
       {left?.nextAfter&&<Action disabled={busy||!!removal} onPress={()=>void perform(async()=>{clearReview();setLeft(await api.listUnsubscribes(left.nextAfter));},true)}>{t("moreUnsubscribes")}</Action>}
     </YStack>
   </>}
 </YStack>;
}
