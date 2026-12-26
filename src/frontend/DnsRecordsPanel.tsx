import React,{useState} from "react";
import {useWindowDimensions} from "react-native";
import {Paragraph,XStack,YStack} from "tamagui";
import {AdminField} from "./AdminField";
import * as api from "./api";
import {CopyField} from "./CopyField";
import {Language,TextKey,translate} from "./i18n";
import {Action,Card,Muted,Subtitle,useColors} from "./ui";

export const recordNames:Record<api.DnsPurpose,string>={ownership:"",dkim:"DKIM",spf:"SPF",dmarc:"DMARC",return_path:"MX",inbound:"MX",client_discovery:"SRV"};
export const titles:Record<api.DnsPurpose,TextKey>={ownership:"dnsOwnershipTitle",dkim:"dnsDkimTitle",spf:"dnsSpfTitle",dmarc:"dnsDmarcTitle",
  return_path:"dnsReturnTitle",inbound:"dnsInboundTitle",client_discovery:"dnsClientTitle"};
const reasons:Record<api.DnsPurpose,TextKey>={ownership:"dnsOwnershipWhy",dkim:"dnsDkimWhy",spf:"dnsSpfWhy",dmarc:"dnsDmarcWhy",
  return_path:"dnsReturnWhy",inbound:"dnsInboundWhy",client_discovery:"dnsClientWhy"};
const statuses:Record<api.DnsStatus,{label:TextKey;mark:string;tone?:"good"|"warn"|"bad"}>={
  published:{label:"dnsPublished",mark:"✓",tone:"good"},missing:{label:"dnsMissing",mark:"✕",tone:"bad"},
  different:{label:"dnsDifferent",mark:"!",tone:"warn"},conflict:{label:"dnsConflict",mark:"!",tone:"bad"},
  unavailable:{label:"dnsCheckImpossible",mark:"?",tone:"warn"},not_configured:{label:"dnsValueUnknown",mark:"…"}};
const remedies:Record<Exclude<api.DnsReason,"not_configured"|"multiple_records">,TextKey>={
  not_found:"dnsNotFound",value_mismatch:"dnsValueMismatch",cname_conflict:"dnsCname",name_doubled:"dnsDoubled",quoted_value:"dnsQuoted",
  dns_unavailable:"dnsNoAnswer",spf_include_missing:"dnsSpfIncludeMissing",spf_redirect:"dnsSpfRedirect",spf_invalid:"dnsSpfInvalid",
  spf_too_many_lookups:"dnsSpfLookups",spf_allows_all:"dnsSpfAll",dmarc_invalid:"dnsDmarcInvalid"};
const mono={whiteSpace:"pre-wrap",wordBreak:"break-all",fontFamily:"monospace"} as const;

function remedy(record:api.DnsRecord,view:api.DnsView):TextKey|null{
  const check=record.check;
  if(!check)return null;
  if(check.status==="published")return record.purpose==="dmarc"?"dnsDmarcKept":"dnsOk";
  if(check.reason===null)return null;
  if(check.reason==="not_configured")return view.transport===null?"dnsChooseDelivery":
    view.transport==="tenant_relay"?"dnsEnterInclude":view.transport==="direct"?"readinessOperator":"dnsAskOperator";
  if(check.reason==="multiple_records")return record.purpose==="spf"?(check.suggestedValue?"dnsSpfMultiple":"dnsSpfMultipleManual"):
    record.purpose==="dmarc"?"dnsDmarcMultiple":"dnsMultiple";
  return remedies[check.reason];
}

// A mail server value is "10 host"; DNS services ask for the two parts apart.
export function mailExchange(value:string):{priority:string;host:string}{
  const space=value.indexOf(" ");
  return {priority:value.slice(0,space),host:value.slice(space+1)};
}

// A service value is "priority weight port target"; DNS services ask for each part apart.
function service(value:string):{priority:string;weight:string;port:string;host:string}{
  const [priority="",weight="",port="",host=""]=value.split(" ");
  return {priority,weight,port,host};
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
  const [expanded,setExpanded]=useState(false);
  const [detailed,setDetailed]=useState(false);
  // On a narrow screen only what has to be typed is shown until more is asked for.
  const narrow=useWindowDimensions().width<700;
  const t=(key:TextKey)=>translate(language,key);
  const c=useColors();
  const status=record.check?statuses[record.check.status]:null;
  const explanation=remedy(record,view);
  const {value,addTerm}=shownValue(record);
  const spf=record.purpose==="spf",done=record.check?.status==="published";
  const mail=record.type==="MX"&&value!==null?mailExchange(value):null;
  const srv=record.type==="SRV"&&value!==null?service(value):null;
  // Several service records share one purpose: the service name tells them apart.
  const title=t(titles[record.purpose])+(record.type==="SRV"?" ("+record.name.split(".")[0]+")":"");
  // A correct record needs no work: only its status is shown until asked for.
  const open=!done||expanded;
  const tone=status?.tone?c[status.tone]:c.text;
  return <Card testID={"dns-record-"+record.purpose} gap="$2" borderLeftWidth={4} borderLeftColor={(status?.tone?tone:c.strong) as never}>
    <XStack flexWrap="wrap" justifyContent="space-between" alignItems="center" gap="$2">
      <Paragraph fontWeight="700" flexShrink={1}>{title}</Paragraph>
      <Paragraph fontSize={12} lineHeight={18} color={c.muted as never} borderWidth={1} borderColor={c.border as never} borderRadius={20} paddingHorizontal={8}>
        {t(record.purpose==="inbound"?"dnsRequiredReceive":record.purpose==="client_discovery"?"dnsOptional":record.requirement==="required"?"dnsRequired":"dnsRecommended")}</Paragraph>
    </XStack>
    <XStack flexWrap="wrap" justifyContent="space-between" alignItems="center" gap="$2">
      <Paragraph fontSize={14} fontWeight="700" color={tone as never}>{status?status.mark+" "+t(status.label):"○ "+t("dnsNotCheckedYet")}</Paragraph>
      {done&&<Action kind="quiet" expanded={open} label={t(open?"hideRecord":"showRecord")+": "+title}
        onPress={()=>setExpanded(!expanded)}>{t(open?"hideRecord":"showRecord")}</Action>}
    </XStack>
    {open&&<YStack gap="$2">
      {explanation&&<Paragraph fontSize={14} lineHeight={21}>{t(explanation)}</Paragraph>}
      <Muted>{t(reasons[record.purpose])}</Muted>
      {record.key&&<Muted>{t(record.key.status==="active"?"dnsKeyActive":record.key.status==="pending"?"dnsKeyPending":"dnsKeyRetiring")}</Muted>}
      {record.check?.reason==="not_configured"&&view.transport===null&&<Action onPress={onDelivery} disabled={busy}>{t("openDelivery")}</Action>}
      {spf&&!done&&<Paragraph fontSize={14} lineHeight={21} fontWeight="600">{t("dnsSpfOne")}</Paragraph>}
      {spf&&!record.check&&<Muted>{t("dnsSpfCheckFirst")}</Muted>}
      {!done&&!!record.check?.observed.length&&<YStack gap="$1">
        <Paragraph fontSize={13} fontWeight="600">{t("dnsFound")}</Paragraph>
        {record.check.observed.map((observed,i)=><Paragraph key={i} fontSize={13} lineHeight={20} selectable color={c.muted as never} style={mono}>{observed}</Paragraph>)}
      </YStack>}
      <YStack gap="$2" paddingTop="$2" borderTopWidth={1} borderColor={c.border as never}>
        <CopyField language={language} label={t("dnsType")} value={record.type} block/>
        <CopyField language={language} label={t("dnsName")} value={record.relativeName} block/>
        {mail&&<CopyField language={language} label={t("dnsPriority")} value={mail.priority} block/>}
        {srv&&<>
          <CopyField language={language} label={t("dnsPriority")} value={srv.priority} block/>
          <CopyField language={language} label={t("dnsWeight")} value={srv.weight} block/>
          <CopyField language={language} label={t("dnsPort")} value={srv.port} block/>
          <CopyField language={language} label={t("dnsTarget")} value={srv.host} block/>
        </>}
        {value!==null&&!srv&&<CopyField language={language} label={t("dnsValue")} value={mail?mail.host:value} block/>}
        {addTerm&&view.spfInclude.value&&<CopyField language={language} label={t("dnsSpfAdd")} value={"include:"+view.spfInclude.value} block/>}
        {narrow&&<Action kind="quiet" expanded={detailed} label={t(detailed?"fewerDetails":"moreDetails")+": "+title}
          onPress={()=>setDetailed(!detailed)}>{t(detailed?"fewerDetails":"moreDetails")}</Action>}
        {(!narrow||detailed)&&<>
          <CopyField language={language} label={t("dnsFullName")} value={record.name} block/>
          <CopyField language={language} label={t("dnsTtl")} value={String(record.ttl)} block/>
        </>}
      </YStack>
      {spf&&view.spfInclude.editable&&<YStack gap="$2">
        <Muted>{t("dnsIncludeHelp")}</Muted>
        <AdminField label={t("dnsIncludeLabel")} value={include} onChange={setInclude} dark={dark} busy={busy} maxLength={270}/>
        <Action disabled={busy} onPress={()=>onSaveInclude(include.trim()||null)}>{t("dnsIncludeSave")}</Action>
      </YStack>}
    </YStack>}
  </Card>;
}

const driftHelp:Record<api.DnsDriftState,TextKey>={missing:"dnsDriftMissing",changed:"dnsDriftChanged",not_published:"dnsDriftNotPublished"};

// Records the portal published that are no longer as it left them. Nothing is repaired without a confirmation.
function DriftWarning({drift,language}:{drift:api.DnsDrift;language:Language}){
  const t=(key:TextKey)=>translate(language,key);
  const c=useColors();
  const when=(value:string)=>new Date(value).toLocaleString(language);
  if(!drift.records.length&&!drift.failure)return null;
  return <Card testID="dns-drift" gap="$2" borderLeftWidth={4} borderLeftColor={c.warn as never}>
    {!!drift.records.length&&<>
      <Paragraph accessibilityRole="header" fontWeight="700" color={c.warn as never}>! {t("dnsDriftTitle")}</Paragraph>
      <Paragraph fontSize={14} lineHeight={21}>{t("dnsDriftIntro")}</Paragraph>
      {drift.records.map(record=><YStack key={record.type+" "+record.name} gap="$1" paddingTop="$2" borderTopWidth={1} borderColor={c.border as never}>
        <Paragraph fontSize={14} fontWeight="700" style={{wordBreak:"break-all"}}>{record.type} · {record.name}</Paragraph>
        <Paragraph fontSize={14} lineHeight={21}>{t(driftHelp[record.state])}</Paragraph>
        {record.state==="changed"&&record.observed.map((value,i)=><Paragraph key={i} fontSize={13} lineHeight={20} selectable color={c.muted as never} style={mono}>{value}</Paragraph>)}
        <Muted>{t("dnsDriftSeen")} {when(record.checkedAt)}</Muted>
      </YStack>)}
    </>}
    {drift.failure&&<Paragraph fontSize={14} lineHeight={21}>{t("dnsDriftUnreadable")}{drift.checkedAt?" ("+when(drift.checkedAt)+")":""}</Paragraph>}
  </Card>;
}

// What needs work first, and what is required before what is only needed to be trusted.
const rank=(record:api.DnsRecord)=>(record.check?.status==="published"?2:0)+(record.requirement==="required"?0:1);

export function DnsRecordsPanel({view,language,dark,busy,onSaveInclude,onDelivery}:{
  view:api.DnsView;language:Language;dark:boolean;busy:boolean;
  onSaveInclude:(include:string|null)=>void;onDelivery:()=>void;
}){
  const t=(key:TextKey)=>translate(language,key);
  return <YStack gap="$3">
    <Subtitle>{t("dnsRecordsTitle")}</Subtitle>
    <Muted>{t("dnsRecordsIntro")}</Muted>
    <Muted>{t("dnsZoneHelp")} {view.zone}</Muted>
    {view.drift&&<DriftWarning drift={view.drift} language={language}/>}
    {[...view.records].sort((a,b)=>rank(a)-rank(b)).map(record=><RecordCard key={record.id+":"+(view.spfInclude.value??"")} record={record} view={view}
      language={language} dark={dark} busy={busy} onSaveInclude={onSaveInclude} onDelivery={onDelivery}/>)}
  </YStack>;
}
