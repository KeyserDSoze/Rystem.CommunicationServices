import React,{useState} from "react";
import {Paragraph,YStack} from "tamagui";
import {AdminField} from "./AdminField";
import * as api from "./api";
import {Language,TextKey,translate} from "./i18n";
import {Choice,mebibyte,positive} from "./mailUi";
import {Action,Actions,Card,Muted,useColors} from "./ui";
import {useAutoLoad,Perform} from "./useAutoLoad";

const fields=["count","perFile","total"] as const;
type Field=typeof fields[number];
const labels:Record<Field,TextKey>={count:"attCount",perFile:"attPerFile",total:"attTotal"};
const megabytes=(bytes:number)=>String(Math.round(bytes/mebibyte*1e6)/1e6);
const shown=(x:api.AttachmentPolicy):Record<Field,string>=>({count:String(x.maxAttachmentsPerMessage),
  perFile:megabytes(x.maxBytesPerAttachment),total:megabytes(x.maxTotalBytesPerMessage)});

/** The organization's rules for the files its applications attach: how many, how large and whether they are checked
 * for viruses. */
export function AttachmentPolicyPanel({language,dark,busy,perform}:{language:Language;dark:boolean;busy:boolean;perform:Perform}){
  const [loaded,setLoaded]=useState<api.AttachmentPolicy|null>(null);
  const [values,setValues]=useState<Record<Field,string>|null>(null);
  const [scan,setScan]=useState<api.MalwareScan>("required");
  const [saved,setSaved]=useState(false);
  const t=(key:TextKey)=>translate(language,key);
  const c=useColors();
  const load=async()=>{
    setLoaded(null);
    const policy=await api.readAttachmentPolicy();
    setLoaded(policy);setValues(shown(policy));setScan(policy.malwareScan);
  };
  useAutoLoad(busy,perform,load);

  // An unchanged size keeps its exact number of bytes.
  const bytes=(field:Field,current:number)=>{
    if(values![field]===shown(loaded!)[field])return current;
    const typed=positive(values![field]);
    return typed===null?null:Math.round(typed*mebibyte);
  };
  const next=():api.AttachmentRules|null=>{
    if(!loaded||!values)return null;
    const count=/^\d{1,2}$/.test(values.count.trim())?Number(values.count.trim()):null;
    const perFile=bytes("perFile",loaded.maxBytesPerAttachment),total=bytes("total",loaded.maxTotalBytesPerMessage);
    const ceilings=loaded.ceilings;
    if(count===null||count>ceilings.maxAttachmentsPerMessage||perFile===null||total===null||perFile<1||perFile>total
      ||total>ceilings.maxBytesPerMessage)return null;
    return {malwareScan:scan,maxAttachmentsPerMessage:count,maxBytesPerAttachment:perFile,maxTotalBytesPerMessage:total};
  };
  const rules=next();
  const choose=(value:api.MalwareScan)=>{setSaved(false);setScan(value);};
  return <YStack gap="$3">
    <Muted>{t("attIntro")}</Muted>
    <Action disabled={busy} onPress={()=>{setSaved(false);void perform(load,true);}}>{t("attLoad")}</Action>
    {loaded&&values&&<>
      {!loaded.attachmentsConfigured&&<Paragraph color={c.warn as never}>{t("attOff")}</Paragraph>}
      {loaded.attachmentsConfigured&&!loaded.scannerConfigured&&scan==="required"&&
        <Paragraph color={c.warn as never}>{t("attNoScanner")}</Paragraph>}
      <Card>
        <Paragraph fontSize={14} fontWeight="600">{t("attScan")}</Paragraph>
        <Actions label={t("attScan")}>
          <Choice disabled={busy} chosen={scan==="required"} onPress={()=>choose("required")}>{t("attScanOn")}</Choice>
          <Choice disabled={busy} chosen={scan==="off"} onPress={()=>choose("off")}>{t("attScanOff")}</Choice>
        </Actions>
        <Muted>{t("attScanHelp")}</Muted>
        {fields.map(name=><AdminField key={name} label={t(labels[name])} value={values[name]} dark={dark} busy={busy}
          maxLength={12} onChange={value=>{setSaved(false);setValues(old=>({...old!,[name]:value}));}}/>)}
        <Muted>{t("attSizeHelp")}</Muted>
        <Muted>{t("attApplies")}</Muted>
        {!rules&&<Paragraph color={c.bad as never}>{t("attInvalid")}</Paragraph>}
        <Action kind="primary" disabled={busy||!rules} onPress={()=>void perform(async()=>{
          setSaved(false);await api.saveAttachmentPolicy(rules!,loaded.version);await load();setSaved(true);},true)}>{t("attSave")}</Action>
        {saved&&<Paragraph accessibilityLiveRegion="polite">{t("attSaved")}</Paragraph>}
      </Card>
    </>}
  </YStack>;
}
