import React,{useState} from "react";
import {Paragraph,XStack,YStack} from "tamagui";
import {AdminField} from "./AdminField";
import * as api from "./api";
import {Language,TextKey} from "./i18n";
import {sendingText} from "./SendingPanel";
import {Action,Actions,Card,Muted,Subtitle,useColors} from "./ui";
import {Perform,useAutoLoad} from "./useAutoLoad";

const labels:Record<api.SendingSettingName,TextKey>={startingPerHour:"sendStartingHour",startingPerDay:"sendStartingDay",
  standardPerHour:"sendStandardHour",standardPerDay:"sendStandardDay",perMessage:"sendPerMessageSet",windowHours:"sendWindow",
  minimumSample:"sendMinSample",minimumHard:"sendMinHard",hardPercent:"sendPercent",complaintWindowHours:"sendComplaintWindow",
  minimumComplaints:"sendMinComplaints",complaintPerMille:"sendComplaintPerMille"};
type Draft={values:Record<api.SendingSettingName,string>;autoPause:boolean;version:number};
type Editing={id:string;kind:"limits"|"pause"|"release";level:api.SendingLevel;hour:string;day:string;reason:string};
const whole=(x:string)=>/^\d{1,8}$/.test(x);
// Complaints are a few per thousand: two decimals.
const complaintRate=(part:number,whole:number)=>whole>0?Math.round(10000*part/whole)/100:0;

/** Every organization's use and delivery results, the platform's defaults, and the pause. For the operator. */
export function SendingPlatformPanel({language,dark,busy,perform}:{language:Language;dark:boolean;busy:boolean;perform:Perform}){
  const {t,percent,event}=sendingText(language);
  const c=useColors();
  const [value,setValue]=useState<api.SendingOverview|null>(null);
  const [draft,setDraft]=useState<Draft|null>(null);
  const [editing,setEditing]=useState<Editing|null>(null);
  const load=async()=>{
    setValue(null);setDraft(null);setEditing(null);
    const read=await api.readSendingOverview();
    setValue(read);
    const values={} as Draft["values"];
    for(const name of api.sendingSettingNames)values[name]=String(read.settings[name]);
    setDraft({values,autoPause:read.settings.autoPause,version:read.settings.version});
  };
  useAutoLoad(busy,perform,load);
  const change=(work:()=>Promise<void>)=>void perform(async()=>{await work();await load();},true);
  const when=(x:string)=>new Date(x).toLocaleString(language);
  const save=(from:Draft)=>change(async()=>{
    const settings={autoPause:from.autoPause,version:from.version} as api.SendingSettings;
    for(const name of api.sendingSettingNames)settings[name]=Number(from.values[name]);
    await api.saveSendingSettings(settings);
  });
  const start=(x:api.SendingOrganization,kind:Editing["kind"])=>setEditing({id:x.organizationId,kind,level:x.level,
    hour:x.ownPerHour===null?"":String(x.ownPerHour),day:x.ownPerDay===null?"":String(x.ownPerDay),reason:""});
  const editor=(x:api.SendingOrganization,now:Editing)=>{
    const set=(changes:Partial<Editing>)=>setEditing({...now,...changes});
    const cancel=<Action kind="quiet" disabled={busy} onPress={()=>setEditing(null)}>{t("cancel")}</Action>;
    if(now.kind==="limits")return <YStack gap="$2">
      <Actions>
        {(["starting","standard"] as const).map(level=><Action key={level} pressed={now.level===level} disabled={busy}
          onPress={()=>set({level})}>{t(level==="starting"?"sendLevelStarting":"sendLevelStandard")}</Action>)}
      </Actions>
      <AdminField label={t("sendOwnHour")} value={now.hour} onChange={hour=>set({hour})} dark={dark} busy={busy} maxLength={7} keyboardType="number-pad"/>
      <AdminField label={t("sendOwnDay")} value={now.day} onChange={day=>set({day})} dark={dark} busy={busy} maxLength={8} keyboardType="number-pad"/>
      <Muted>{t("sendOwnHelp")}</Muted>
      <Actions>
        <Action kind="primary" disabled={busy||[now.hour,now.day].some(v=>v!==""&&!whole(v))}
          onPress={()=>change(()=>api.saveSendingLimits(x.organizationId,{level:now.level,
            perHour:now.hour===""?null:Number(now.hour),perDay:now.day===""?null:Number(now.day),version:x.version}))}>{t("sendSaveLimits")}</Action>
        {cancel}
      </Actions>
    </YStack>;
    const release=now.kind==="release";
    return <YStack gap="$2">
      <AdminField label={t(release?"sendReleaseReason":"sendPauseReason")} value={now.reason} onChange={reason=>set({reason})} dark={dark} busy={busy} maxLength={500}/>
      <Actions>
        <Action kind={release?"primary":"danger"} disabled={busy||!now.reason.trim()}
          onPress={()=>change(()=>(release?api.releaseSending:api.pauseSending)(x.organizationId,now.reason.trim(),x.version))}>
          {t(release?"sendRelease":"sendPauseNow")}</Action>
        {!release&&cancel}
      </Actions>
    </YStack>;
  };
  return <YStack gap="$3">
    <Action disabled={busy} onPress={()=>void perform(load,true)}>{t("sendOpLoad")}</Action>
    {value&&<>
      <YStack gap="$2"><Subtitle>{t("sendOrganizations")}</Subtitle>
        {value.settings.autoPause&&<Muted>{t("sendOpComplaintRule",{complaints:value.settings.minimumComplaints,
          percent:value.settings.complaintPerMille/10,hours:value.settings.complaintWindowHours})}</Muted>}
      </YStack>
      {value.organizations.map(x=>{
        // A paused organization is released from here at once; other changes are opened on demand.
        const now=editing?.id===x.organizationId?editing
          :x.paused?{id:x.organizationId,kind:"release" as const,level:x.level,hour:"",day:"",reason:""}:null;
        return <Card key={x.organizationId} testID={"sending-org-"+x.organizationId} borderColor={(x.paused?c.bad:c.border) as never}>
          <XStack flexWrap="wrap" alignItems="center" justifyContent="space-between" gap="$2">
            <Paragraph fontSize={17} fontWeight="700" flexShrink={1} style={{wordBreak:"break-word"}}>{x.organizationName}</Paragraph>
            <Muted>{t(x.level==="starting"?"sendLevelStarting":"sendLevelStandard")}</Muted>
          </XStack>
          <Paragraph>{t("sendHour",{used:x.used.lastHour,limit:x.perHour,percent:percent(x.used.lastHour,x.perHour)})}</Paragraph>
          <Paragraph>{t("sendDay",{used:x.used.lastDay,limit:x.perDay,percent:percent(x.used.lastDay,x.perDay)})}</Paragraph>
          <Paragraph>{t("sendOpFailures",{permanent:x.failures.permanent,answered:x.failures.answered,
            percent:percent(x.failures.permanent,x.failures.answered)})}</Paragraph>
          <Paragraph>{t("sendOpComplaints",{complaints:x.complaints.complaints,answered:x.complaints.answered,
            percent:complaintRate(x.complaints.complaints,x.complaints.answered)})}</Paragraph>
          <Paragraph>{t("sendOpContent",{day:x.contentRefused.lastDay,month:x.contentRefused.lastMonth})}</Paragraph>
          {x.contentUnchecked.lastMonth>0&&<Paragraph fontWeight="600">
            {t("sendOpUnchecked",{day:x.contentUnchecked.lastDay,month:x.contentUnchecked.lastMonth})}</Paragraph>}
          {x.paused&&<Paragraph color={c.bad as never} fontWeight="600">
            {t(x.paused.automatic?"sendEvAuto":"sendEvPaused")} · {when(x.paused.since)}{x.paused.reason?": "+x.paused.reason:""}</Paragraph>}
          {now&&editor(x,now)}
          {now?.kind!=="limits"&&now?.kind!=="pause"&&<Actions>
            <Action disabled={busy} onPress={()=>start(x,"limits")}>{t("sendChangeLimits")}</Action>
            {!x.paused&&<Action kind="danger" disabled={busy} onPress={()=>start(x,"pause")}>{t("sendPause")}</Action>}
          </Actions>}
        </Card>;
      })}
      {draft&&<Card testID="sending-defaults">
        <Subtitle>{t("sendOpDefaults")}</Subtitle>
        {api.sendingSettingNames.map(name=><AdminField key={name} label={t(labels[name])} value={draft.values[name]}
          onChange={text=>setDraft({...draft,values:{...draft.values,[name]:text}})} dark={dark} busy={busy} maxLength={8} keyboardType="number-pad"/>)}
        <Action pressed={draft.autoPause} disabled={busy} onPress={()=>setDraft({...draft,autoPause:!draft.autoPause})}>
          {t(draft.autoPause?"sendAutoOn":"sendAutoOff")}</Action>
        <Action kind="primary" disabled={busy||api.sendingSettingNames.some(name=>!whole(draft.values[name]))}
          onPress={()=>save(draft)}>{t("sendSaveDefaults")}</Action>
      </Card>}
      {value.history.length>0&&<Card gap="$2">
        <Subtitle>{t("sendOpHistory")}</Subtitle>
        {value.history.map((x,index)=><Paragraph key={index} fontSize={14}>
          {when(x.at)} · {event(x.action)}{x.organizationName?" · "+x.organizationName:""}{x.by?" · "+x.by:""}{x.reason?": "+x.reason:""}</Paragraph>)}
      </Card>}
    </>}
  </YStack>;
}
