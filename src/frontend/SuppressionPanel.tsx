import React,{useState} from "react";
import {TextInput} from "react-native";
import {Button,H2,Paragraph,YStack,XStack} from "tamagui";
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
 const t=(key:Parameters<typeof translate>[1])=>translate(language,key);
 const clearReview=()=>{setRelease(null);setReason(null);setConfirmHold(false);};
 const reload=async()=>{clearReview();setPage(null);setHold(null);setLoaded(false);
   const p=await api.listSuppressions();const h=await api.readHold();setPage(p);setHold(h);setLoaded(true);};
 const mutate=(action:()=>Promise<void>)=>void perform(async()=>{clearReview();setPage(null);setHold(null);setLoaded(false);await action();await reload();},true);
 return <YStack gap="$3">
   <H2 size="$6">{t("suppressions")}</H2>
   <Button disabled={busy} onPress={()=>void perform(reload,true)}>{t("loadSuppressions")}</Button>
   {loaded&&<>
     <Paragraph>{t("holdStatus")}: {t(hold?"held":"notHeld")}</Paragraph>
     {hold&&<YStack gap="$2" borderWidth={1} borderColor="$borderColor" padding="$3" borderRadius="$4">
       <Paragraph>{t("holdRemaining")}: {hold.remaining}</Paragraph>
       <Paragraph>{t(hold.evidenceComplete?"completeEvidence":"incompleteEvidence")}</Paragraph>
       {confirmHold?<><Paragraph>{t("reconcileWarning")}</Paragraph>
         <Button disabled={busy} onPress={()=>mutate(()=>api.reconcileHold(hold.revision))}>{t("confirmReconcile")}</Button>
         <Button disabled={busy} onPress={clearReview}>{t("cancel")}</Button>
       </>:<Button disabled={busy||!!release} onPress={()=>setConfirmHold(true)}>{t("reconcileHold")}</Button>}
     </YStack>}
     <Paragraph>{t("suppressAddress")}</Paragraph>
     <TextInput accessibilityLabel={t("suppressAddress")} value={address} onChangeText={setAddress} editable={!busy} maxLength={254}
       autoCapitalize="none" autoCorrect={false} keyboardType="email-address"
       style={{minHeight:46,padding:12,borderWidth:1,borderRadius:8,borderColor:dark?"#64748b":"#94a3b8",color:dark?"#f8fafc":"#172033"}}/>
     <Button disabled={busy||!address.trim()||!!release||confirmHold} onPress={()=>mutate(async()=>{await api.addSuppression(address.trim());setAddress("");})}>{t("addSuppression")}</Button>
     {page?.entries.length===0&&<Paragraph>{t("noSuppressions")}</Paragraph>}
     {page?.entries.map(x=><YStack key={x.revision} gap="$2" borderWidth={1} borderColor="$borderColor" padding="$3" borderRadius="$4">
       <Paragraph>{x.address}</Paragraph>
       <Paragraph>{t(x.source==="manual"?"manualSuppression":"hardBounceSuppression")} · {new Date(x.createdAt).toLocaleDateString(language)}</Paragraph>
       {x.source==="manual"&&x.canRelease?(release?.revision===x.revision?<><Paragraph>{t("releaseWarning")}</Paragraph>
         <Button disabled={busy} variant={reason==="confirmed_error"?undefined:"outlined"} onPress={()=>setReason("confirmed_error")}>{t("confirmedError")}{reason==="confirmed_error"?" ✓":""}</Button>
         <Button disabled={busy} variant={reason==="confirmed_reconsent"?undefined:"outlined"} onPress={()=>setReason("confirmed_reconsent")}>{t("confirmedReconsent")}{reason==="confirmed_reconsent"?" ✓":""}</Button>
         <XStack flexWrap="wrap" gap="$2"><Button disabled={busy||!reason} onPress={()=>{if(reason)mutate(()=>api.releaseSuppression(x,reason));}}>{t("confirmRelease")}</Button>
         <Button disabled={busy} onPress={clearReview}>{t("cancel")}</Button></XStack>
       </>:<Button disabled={busy||!!release||confirmHold} onPress={()=>{clearReview();setRelease(x);}}>{t("releaseSuppression")}</Button>):<Paragraph>{t("protectedSuppression")}</Paragraph>}
     </YStack>)}
     {page?.nextAfter&&<Button disabled={busy||!!release||confirmHold} onPress={()=>void perform(async()=>{clearReview();setPage(await api.listSuppressions(page.nextAfter));},true)}>{t("nextPage")}</Button>}
   </>}
 </YStack>;
}
