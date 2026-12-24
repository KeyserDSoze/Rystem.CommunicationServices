import React,{useState} from "react";
import {Paragraph,YStack} from "tamagui";
import {Action} from "./ui";
import * as api from "./api";
import {Language,TextKey,translate} from "./i18n";
const labels:Record<api.PublicationDiagnostics["spf"]["status"],TextKey>={present:"publicationPresent",missing:"publicationMissing",multiple:"publicationMultiple",unavailable:"publicationUnavailable",malformed:"publicationMalformed"};
export function DomainDiagnosticsPanel({domain,language,busy,perform}:{
 domain:api.Domain;language:Language;busy:boolean;perform:(action:()=>Promise<void>,authenticated?:boolean)=>Promise<void>;
}){
 const [result,setResult]=useState<api.PublicationDiagnostics|null>(null);
 const [observed,setObserved]=useState<number|null>(null);
 const t=(key:TextKey)=>translate(language,key);
 return <YStack gap="$2">
   <Action disabled={busy||!domain.enabled||!domain.claimed||!domain.verified} onPress={()=>void perform(async()=>{setResult(null);setObserved(null);setResult(await api.diagnoseDomain(domain.id));setObserved(Date.now());},true)}>{t("diagnoseDomain")}</Action>
   {result&&<YStack gap="$1"><Paragraph fontWeight="600">{t("publicationOnly")}</Paragraph>
     <Paragraph>SPF: {t(labels[result.spf.status])}</Paragraph>
     <Paragraph>DMARC: {t(labels[result.dmarc.status])}</Paragraph>
     {result.dmarc.status==="present"&&<>
       <Paragraph>{t("publishedPolicy")}: {result.dmarc.policy??t("notPublished")}</Paragraph>
       <Paragraph>adkim: {result.dmarc.dkimAlignment??"—"} · aspf: {result.dmarc.spfAlignment??"—"} · t: {result.dmarc.testMode??"—"}</Paragraph>
     </>}
     {observed!==null&&<Paragraph>{t("checkedAt")}: {new Date(observed).toLocaleString(language)}</Paragraph>}
     <Action kind="quiet" disabled={busy} onPress={()=>{setResult(null);setObserved(null);}}>{t("dismiss")}</Action>
   </YStack>}
 </YStack>;
}
