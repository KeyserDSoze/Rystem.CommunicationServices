import React,{useState} from "react";
import {Paragraph,YStack} from "tamagui";
import {AdminField} from "./AdminField";
import * as api from "./api";
import {Language,TextKey,translate} from "./i18n";
import {Choice,MailOff,gibibyte,mebibyte,positive,useMailLoad,whole} from "./mailUi";
import {Action,Actions,Card,Muted} from "./ui";
import {Perform} from "./useAutoLoad";

const fields=["maxSize","allowed","blocked","quota","count","bin","retention","rate"] as const;
type Field=typeof fields[number];
const labels:Record<Field,TextKey>={maxSize:"msMaxSize",allowed:"msAllowed",blocked:"msBlocked",quota:"msQuota",count:"msCount",bin:"msBin",
  retention:"msRetention",rate:"msRate"};
const rules=(text:string)=>text.split(/[\s,;]+/).filter(Boolean);
const round=(value:number)=>String(Math.round(value*100)/100);
const shown=(x:api.MailSettings):Record<Field,string>=>({maxSize:round(x.maxMessageBytes/mebibyte),allowed:x.allowedSenders.join(" "),
  blocked:x.blockedSenders.join(" "),quota:round(x.defaultQuotaBytes/gibibyte),count:String(x.defaultQuotaMessages),bin:String(x.trashJunkDays),
  retention:x.retentionDays===null?"":String(x.retentionDays),rate:String(x.acceptPerMinute)});

export function MailSettingsPanel({language,dark,busy,perform}:{language:Language;dark:boolean;busy:boolean;perform:Perform}){
  const [loaded,setLoaded]=useState<api.MailSettings|null>(null);
  const [values,setValues]=useState<Record<Field,string>|null>(null);
  const [scan,setScan]=useState(true);
  const [junk,setJunk]=useState(false);
  const [saved,setSaved]=useState(false);
  const t=(key:TextKey)=>translate(language,key);
  const {state,reload}=useMailLoad(busy,perform,async()=>{
    const settings=await api.readMailSettings();
    setLoaded(settings);setValues(shown(settings));setScan(settings.malwareScanRequired);setJunk(settings.dmarcRejectToJunk);
  });
  if(state==="off")return <MailOff language={language}/>;

  // An unchanged size keeps its exact number of bytes.
  const bytes=(field:Field,unit:number,current:number)=>values![field]===shown(loaded!)[field]?current
    :positive(values![field])===null?null:Math.round(positive(values![field])!*unit);
  const next=():api.MailSettings|null=>{
    if(!loaded||!values)return null;
    const size=bytes("maxSize",mebibyte,loaded.maxMessageBytes),quota=bytes("quota",gibibyte,loaded.defaultQuotaBytes);
    const messages=whole(values.count),bin=whole(values.bin),rate=whole(values.rate),retention=values.retention.trim()?whole(values.retention):null;
    if(size===null||quota===null||messages===null||bin===null||rate===null||values.retention.trim()&&retention===null)return null;
    return {malwareScanRequired:scan,maxMessageBytes:size,dmarcRejectToJunk:junk,allowedSenders:rules(values.allowed),
      blockedSenders:rules(values.blocked),defaultQuotaBytes:quota,defaultQuotaMessages:messages,trashJunkDays:bin,retentionDays:retention,
      acceptPerMinute:rate,version:loaded.version};
  };
  const settings=next();
  const field=(name:Field,maximum:number)=><AdminField label={t(labels[name])} value={values![name]}
    onChange={value=>{setSaved(false);setValues(old=>({...old!,[name]:value}));}} dark={dark} busy={busy} maxLength={maximum}/>;
  return <YStack gap="$3">
    <Muted>{t("msIntro")}</Muted>
    <Action disabled={busy} onPress={()=>{setSaved(false);void perform(reload,true);}}>{t("loadMailSettings")}</Action>
    {state==="ready"&&values&&<Card>
      <Paragraph fontSize={14} fontWeight="600">{t("msScan")}</Paragraph>
      <Actions>
        <Choice disabled={busy} chosen={scan} onPress={()=>{setSaved(false);setScan(true);}}>{t("msScanOn")}</Choice>
        <Choice disabled={busy} chosen={!scan} onPress={()=>{setSaved(false);setScan(false);}}>{t("msScanOff")}</Choice>
      </Actions>
      <Muted>{t("msScanHelp")}</Muted>
      {field("maxSize",6)}
      <Paragraph fontSize={14} fontWeight="600">{t("msReject")}</Paragraph>
      <Actions>
        <Choice disabled={busy} chosen={!junk} onPress={()=>{setSaved(false);setJunk(false);}}>{t("msRejectRefuse")}</Choice>
        <Choice disabled={busy} chosen={junk} onPress={()=>{setSaved(false);setJunk(true);}}>{t("msRejectJunk")}</Choice>
      </Actions>
      {field("allowed",4000)}
      {field("blocked",4000)}
      {field("quota",10)}
      {field("count",8)}
      {field("bin",4)}
      {field("retention",5)}
      {field("rate",5)}
      <Action kind="primary" disabled={busy||!settings} onPress={()=>void perform(async()=>{
        setSaved(false);await api.saveMailSettings(settings!);await reload();setSaved(true);},true)}>{t("saveMailSettings")}</Action>
      {saved&&<Paragraph accessibilityLiveRegion="polite">{t("msSaved")}</Paragraph>}
    </Card>}
  </YStack>;
}
