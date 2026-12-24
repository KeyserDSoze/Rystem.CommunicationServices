import React,{useState} from "react";
import {Button,H3,Paragraph,XStack,YStack} from "tamagui";
import {AdminField} from "./AdminField";
import * as api from "./api";
import {CopyField} from "./CopyField";
import {Language,TextKey,translate} from "./i18n";

const titles:Record<api.DnsPurpose,TextKey>={ownership:"dnsOwnershipTitle",dkim:"dnsDkimTitle",spf:"dnsSpfTitle",dmarc:"dnsDmarcTitle"};
const reasons:Record<api.DnsPurpose,TextKey>={ownership:"dnsOwnershipWhy",dkim:"dnsDkimWhy",spf:"dnsSpfWhy",dmarc:"dnsDmarcWhy"};
const statuses:Record<api.DnsStatus,{label:TextKey;mark:string;tone?:"good"|"warn"|"bad"}>={
  published:{label:"dnsPublished",mark:"✓",tone:"good"},missing:{label:"dnsMissing",mark:"✕",tone:"bad"},
  different:{label:"dnsDifferent",mark:"!",tone:"warn"},conflict:{label:"dnsConflict",mark:"!",tone:"bad"},
  unavailable:{label:"dnsCheckImpossible",mark:"?",tone:"warn"},not_configured:{label:"dnsValueUnknown",mark:"…"}};
const remedies:Record<Exclude<api.DnsReason,"not_configured"|"multiple_records">,TextKey>={
  not_found:"dnsNotFound",value_mismatch:"dnsValueMismatch",cname_conflict:"dnsCname",name_doubled:"dnsDoubled",quoted_value:"dnsQuoted",
  dns_unavailable:"dnsNoAnswer",spf_include_missing:"dnsSpfIncludeMissing",spf_redirect:"dnsSpfRedirect",spf_invalid:"dnsSpfInvalid",
  spf_too_many_lookups:"dnsSpfLookups",spf_allows_all:"dnsSpfAll",dmarc_invalid:"dnsDmarcInvalid"};
export const tones=(dark:boolean)=>({good:dark?"#86efac":"#166534",warn:dark?"#fcd34d":"#92400e",bad:dark?"#fca5a5":"#991b1b"});
const mono={whiteSpace:"pre-wrap",wordBreak:"break-all",fontFamily:"monospace"} as const;

function remedy(record:api.DnsRecord,view:api.DnsView):TextKey|null{
  const check=record.check;
  if(!check)return null;
  if(check.status==="published")return record.purpose==="dmarc"?"dnsDmarcKept":"dnsOk";
  if(check.reason===null)return null;
  if(check.reason==="not_configured")return view.transport===null?"dnsChooseDelivery":
    view.transport==="tenant_relay"?"dnsEnterInclude":view.transport==="direct"?"directUnavailable":"dnsAskOperator";
  if(check.reason==="multiple_records")return record.purpose==="spf"?(check.suggestedValue?"dnsSpfMultiple":"dnsSpfMultipleManual"):
    record.purpose==="dmarc"?"dnsDmarcMultiple":"dnsMultiple";
  return remedies[check.reason];
}

// What to copy. An SPF record that exists is extended or left to its owner, never joined by a second one.
function shownValue(record:api.DnsRecord):{value:string|null;addTerm:boolean}{
  const check=record.check;
  if(check?.suggestedValue)return {value:check.suggestedValue,addTerm:false};
  if(check?.status==="published"&&(record.purpose==="spf"||record.purpose==="dmarc"))return {value:check.observed[0]??record.value,addTerm:false};
  if(record.purpose==="spf"&&(check?.reason==="spf_redirect"||check?.reason==="spf_invalid"||
    check?.reason==="spf_too_many_lookups"||check?.reason==="multiple_records"))return {value:null,addTerm:true};
  if(record.purpose==="dmarc"&&check?.reason==="multiple_records")return {value:null,addTerm:false};
  return {value:record.value,addTerm:false};
}

function RecordCard({record,view,language,dark,busy,onSaveInclude,onDelivery}:{
  record:api.DnsRecord;view:api.DnsView;language:Language;dark:boolean;busy:boolean;
  onSaveInclude:(include:string|null)=>void;onDelivery:()=>void;
}){
  const [include,setInclude]=useState(view.spfInclude.value??"");
  const t=(key:TextKey)=>translate(language,key);
  const status=record.check?statuses[record.check.status]:null;
  const explanation=remedy(record,view);
  const {value,addTerm}=shownValue(record);
  const spf=record.purpose==="spf",done=record.check?.status==="published";
  return <YStack testID={"dns-record-"+record.purpose} borderWidth={1} borderColor="$borderColor" borderRadius="$4" padding="$3" gap="$2">
    <XStack flexWrap="wrap" justifyContent="space-between" alignItems="center" gap="$2">
      <Paragraph fontWeight="700" flexShrink={1}>{t(titles[record.purpose])}</Paragraph>
      <Paragraph size="$2" borderWidth={1} borderColor="$borderColor" borderRadius="$3" paddingHorizontal="$2">
        {t(record.requirement==="required"?"dnsRequired":"dnsRecommended")}</Paragraph>
    </XStack>
    <Paragraph size="$2">{t(reasons[record.purpose])}</Paragraph>
    {record.key&&<Paragraph size="$2">{t(record.key.status==="active"?"dnsKeyActive":record.key.status==="pending"?"dnsKeyPending":"dnsKeyRetiring")}</Paragraph>}
    <Paragraph fontWeight="700" {...(status?.tone?{color:tones(dark)[status.tone]}:{})}>
      {status?status.mark+" "+t(status.label):"○ "+t("dnsNotCheckedYet")}</Paragraph>
    {explanation&&<Paragraph>{t(explanation)}</Paragraph>}
    {record.check?.reason==="not_configured"&&view.transport===null&&<Button onPress={onDelivery} disabled={busy}>{t("openDelivery")}</Button>}
    {spf&&!done&&<Paragraph fontWeight="600">{t("dnsSpfOne")}</Paragraph>}
    {spf&&!record.check&&<Paragraph size="$2">{t("dnsSpfCheckFirst")}</Paragraph>}
    {!done&&!!record.check?.observed.length&&<YStack gap="$1">
      <Paragraph size="$2" fontWeight="600">{t("dnsFound")}</Paragraph>
      {record.check.observed.map((observed,i)=><Paragraph key={i} size="$2" selectable style={mono}>{observed}</Paragraph>)}
    </YStack>}
    <CopyField language={language} label={t("dnsName")} value={record.relativeName} block/>
    <CopyField language={language} label={t("dnsFullName")} value={record.name} block/>
    {value!==null&&<CopyField language={language} label={t("dnsValue")} value={value} block/>}
    {addTerm&&view.spfInclude.value&&<CopyField language={language} label={t("dnsSpfAdd")} value={"include:"+view.spfInclude.value} block/>}
    <XStack flexWrap="wrap" gap="$5">
      <CopyField language={language} label={t("dnsType")} value={record.type}/>
      <CopyField language={language} label={t("dnsTtl")} value={String(record.ttl)}/>
    </XStack>
    {spf&&view.spfInclude.editable&&<YStack gap="$2">
      <Paragraph size="$2">{t("dnsIncludeHelp")}</Paragraph>
      <AdminField label={t("dnsIncludeLabel")} value={include} onChange={setInclude} dark={dark} busy={busy} maxLength={270}/>
      <Button disabled={busy} onPress={()=>onSaveInclude(include.trim()||null)}>{t("dnsIncludeSave")}</Button>
    </YStack>}
  </YStack>;
}

export function DnsRecordsPanel({view,language,dark,busy,problem,onCheck,onSaveInclude,onDelivery}:{
  view:api.DnsView;language:Language;dark:boolean;busy:boolean;problem:api.ApiFailure|null;
  onCheck:()=>void;onSaveInclude:(include:string|null)=>void;onDelivery:()=>void;
}){
  const t=(key:TextKey)=>translate(language,key);
  const trouble=problem&&(problem.status===429?t("dnsRetryIn")+" "+(problem.retryAfter??60)+" "+t("dnsSeconds"):
    t(problem.status===409?"versionConflict":"dnsCheckFailed"));
  return <YStack gap="$3">
    <H3 size="$5">{t("dnsRecordsTitle")}</H3>
    <Paragraph>{t("dnsRecordsIntro")}</Paragraph>
    <Paragraph size="$2">{t("dnsZoneHelp")} {view.zone}</Paragraph>
    <Button disabled={busy} onPress={onCheck}>{t("checkAgain")}</Button>
    {view.checkedAt&&<Paragraph size="$2" testID="dns-checked-at">{t("dnsLastChecked")} {new Date(view.checkedAt).toLocaleString(language)}</Paragraph>}
    {trouble&&<Paragraph testID="dns-check-problem" accessibilityRole="alert" color={tones(dark).warn}>{trouble}</Paragraph>}
    {view.records.map(record=><RecordCard key={record.id+":"+(view.spfInclude.value??"")} record={record} view={view} language={language} dark={dark}
      busy={busy} onSaveInclude={onSaveInclude} onDelivery={onDelivery}/>)}
  </YStack>;
}
