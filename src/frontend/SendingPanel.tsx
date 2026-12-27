import React,{useState} from "react";
import {Paragraph,YStack} from "tamagui";
import {Action,Card,Muted,Subtitle,useColors} from "./ui";
import {useAutoLoad,Perform} from "./useAutoLoad";
import * as api from "./api";
import {Language,TextKey,translate} from "./i18n";

export function sendingText(language:Language){
  const t=(key:TextKey,values:Record<string,string|number>={})=>Object.entries(values)
    .reduce((text,[name,value])=>text.replace("{"+name+"}",()=>typeof value==="number"?value.toLocaleString(language):value),translate(language,key));
  const percent=(part:number,whole:number)=>whole>0?Math.round(100*part/whole):0;
  const events:Record<string,TextKey>={paused:"sendEvPaused",paused_automatically:"sendEvAuto",released:"sendEvReleased",
    limits:"sendEvLimits",settings:"sendEvSettings"};
  const event=(action:string)=>events[action]?t(events[action]):action;
  return {t,percent,event};
}

/** What the organization may send, how close it is and, when paused, why and what to do. */
export function SendingPanel({language,busy,perform,onPaused}:{language:Language;busy:boolean;perform:Perform;
  onPaused:(paused:boolean)=>void}){
  const {t,percent,event}=sendingText(language);
  const c=useColors();
  const [value,setValue]=useState<api.SendingView|null>(null);
  const load=async()=>{setValue(null);const read=await api.readSending();setValue(read);onPaused(read.paused!==null);};
  useAutoLoad(busy,perform,load);
  const when=(x:string)=>new Date(x).toLocaleString(language);
  const window=(key:"sendHour"|"sendDay",used:number,limit:number)=><YStack gap="$1">
    <Paragraph fontSize={16} fontWeight="700">{t(key,{used,limit,percent:percent(used,limit)})}</Paragraph>
    {used>=limit?<Paragraph color={c.bad as never}>{t("sendReached")}</Paragraph>
      :used*100>=limit*80&&<Paragraph color={c.warn as never}>{t("sendNear")}</Paragraph>}
  </YStack>;
  const pause=value?.paused;
  return <YStack gap="$3">
    <Muted>{t("sendIntro")}</Muted>
    <Action disabled={busy} onPress={()=>void perform(load,true)}>{t("sendLoad")}</Action>
    {value&&<>
      {pause&&<Card testID="sending-paused" borderColor={c.bad as never}>
        <Subtitle>{t("sendPausedTitle")}</Subtitle>
        <Muted>{t("sendPausedSince")} {when(pause.since)}</Muted>
        <Paragraph>{!pause.automatic?t("sendPausedManual",{reason:pause.reason??""})
          :pause.complaints?t("sendPausedComplaints",{complaints:pause.complaints,answered:pause.answered??0})
          :t("sendPausedAutomatic",{failures:pause.failures??0,answered:pause.answered??0})}</Paragraph>
        <Paragraph fontWeight="600">{t(!pause.automatic?"sendPausedManualDo":pause.complaints?"sendPausedComplaintsDo":"sendPausedDo")}</Paragraph>
        <Muted>{t("sendQueued")}</Muted>
      </Card>}
      <Card testID="sending-limits">
        {window("sendHour",value.used.lastHour,value.limits.perHour)}
        {window("sendDay",value.used.lastDay,value.limits.perDay)}
        <Paragraph>{t("sendPerMessage",{limit:value.limits.perMessage})}</Paragraph>
        {value.level==="starting"&&<Muted>{t("sendStarting")}</Muted>}
      </Card>
      <Card testID="sending-results">
        <Subtitle>{t("sendResults")}</Subtitle>
        <Paragraph>{t("sendFailures",{hours:value.failures.windowHours,permanent:value.failures.permanent,answered:value.failures.answered})}</Paragraph>
        {value.failures.automaticPause&&<Muted>{t("sendRule",{answered:value.failures.minimumAnswered,
          failures:value.failures.minimumFailures,percent:value.failures.percent})}</Muted>}
        <Paragraph>{t("sendComplaints",{hours:value.complaints.windowHours,complaints:value.complaints.complaints,answered:value.complaints.answered})}</Paragraph>
        {value.failures.automaticPause&&<Muted>{t("sendComplaintRule",{complaints:value.complaints.minimumComplaints,
          percent:value.complaints.perMille/10})}</Muted>}
      </Card>
      {value.history.length>0&&<Card testID="sending-history" gap="$2">
        <Subtitle>{t("sendHistory")}</Subtitle>
        {value.history.map((x,index)=><Paragraph key={index} fontSize={14}>
          {when(x.at)} · {event(x.action)}{x.reason?": "+x.reason:""}</Paragraph>)}
      </Card>}
    </>}
  </YStack>;
}
