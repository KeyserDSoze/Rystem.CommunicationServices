import React,{useState} from "react";
import {Paragraph,YStack} from "tamagui";
import {Action,Card,Muted,Subtitle,useColors} from "./ui";
import {CopyField} from "./CopyField";
import {useAutoLoad,Perform} from "./useAutoLoad";
import {mailExchange} from "./DnsRecordsPanel";
import * as api from "./api";
import {Language,TextKey,translate} from "./i18n";

const names:Record<api.ReadinessRecord,string>={return_mx:"MX",spf:"SPF",dmarc:"DMARC",dkim:"DKIM"};

/** For direct delivery: what each sender domain needs, and whether it is published. */
export function SenderReadinessPanel({language,busy,perform}:{language:Language;busy:boolean;perform:Perform}){
  const [view,setView]=useState<api.SenderReadinessView|null>(null);
  const t=(key:TextKey)=>translate(language,key);
  const c=useColors();
  const load=async()=>setView(await api.readSenderReadiness());
  useAutoLoad(busy,perform,load);
  if(!view)return <Action disabled={busy} onPress={()=>void perform(load,true)}>{t("retry")}</Action>;
  return <YStack gap="$3">
    <Subtitle>{t("readinessTitle")}</Subtitle>
    {(!view.bounceHost||!view.spfInclude)&&<Paragraph color={c.warn as never}>{t("readinessOperator")}</Paragraph>}
    {view.domains.length===0&&<Paragraph>{t("readinessNone")}</Paragraph>}
    {view.domains.map(domain=><Card key={domain.domainId} testID={"readiness-"+domain.domain} gap="$2">
      <Paragraph fontWeight="700" style={{wordBreak:"break-all"}}>{domain.domain}</Paragraph>
      <Paragraph fontSize={14} fontWeight="700" color={(domain.ready?c.good:c.warn) as never}>{t(domain.ready?"readinessReady":"readinessNotReady")}</Paragraph>
      {domain.missing.length>0&&<Paragraph fontSize={14}>{t("readinessMissing")} {domain.missing.map(x=>names[x]).join(", ")}</Paragraph>}
      <Muted>{domain.checkedAt?t("dnsLastChecked")+" "+new Date(domain.checkedAt).toLocaleString(language):t("dnsNotCheckedYet")}</Muted>
      {domain.records.filter(record=>record.value!==null).map(record=>{
        const mail=record.type==="MX"?mailExchange(record.value!):null;
        return <YStack key={record.id} testID={"record-"+record.id} gap="$2" paddingTop="$2" borderTopWidth={1} borderColor={c.border as never}>
          <Paragraph fontSize={14} fontWeight="700">{names[record.id]}</Paragraph>
          <CopyField language={language} label={t("dnsType")} value={record.type} block/>
          <CopyField language={language} label={t("dnsFullName")} value={record.name} block/>
          {mail&&<CopyField language={language} label={t("dnsPriority")} value={mail.priority} block/>}
          <CopyField language={language} label={t("dnsValue")} value={mail?mail.host:record.value!} block/>
        </YStack>;
      })}
      <Action disabled={busy} label={t("readinessCheck")+": "+domain.domain}
        onPress={()=>void perform(async()=>setView(await api.checkSenderReadiness(domain.domainId)),true)}>{t("readinessCheck")}</Action>
    </Card>)}
  </YStack>;
}
