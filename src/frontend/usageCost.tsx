import React from "react";
import {Paragraph} from "tamagui";
import * as api from "./api";
import {Language,TextKey,translate} from "./i18n";

// What the billing service says became of a day at Microsoft.
const sentStates:Record<string,TextKey>={pending:"msWaiting",submitted:"msWaiting",accepted:"msAccepted",duplicate:"msAccepted",
  failed:"msRetry",skipped:"msSkipped",conflict:"msConflict"};

/** Numbers and cost exactly as the billing service gave them: no rounding, no total. */
export function usageText(language:Language){
  const t=(key:TextKey)=>translate(language,key);
  const number=(x:number)=>x.toLocaleString(language,{maximumFractionDigits:10});
  const meterName=(meter:string|null,tagCode:string|null)=>meter==="email"?t("subEmails"):tagCode??meter??"";
  const cost=(ratedPau:number|null|undefined)=>t("subCost")+": "+(ratedPau===null||ratedPau===undefined?t("subNotRated"):number(ratedPau)+" PAU");
  const sent=(event:api.UsageDay["usageEvent"])=>{
    if(!event||event.quantity===null)return null;
    const state=event.status===null?null:sentStates[event.status];
    return t("subSent")+": "+number(event.quantity)+" PAU"+(event.status?" ("+(state?t(state):event.status)+")":"");
  };
  return {t,number,meterName,cost,sent};
}

/** One day: a line for each tag, and what went to Microsoft. */
export function UsageDayLines({language,day,tagName,detailed}:{language:Language;day:api.UsageDay;
  tagName:(tag:api.TagUsage)=>string;detailed:boolean}){
  const {t,number,cost,sent}=usageText(language);
  const reported=sent(day.usageEvent);
  return <>
    {day.tags.map(tag=><Paragraph key={tag.tagCode} fontSize={14}>
      {detailed?"":day.date+" · "}{tagName(tag)}{tag.quantity===null?"":": "+number(tag.quantity)}
      {detailed&&tag.includedQuantity!==null?" · "+t("subIncluded")+": "+number(tag.includedQuantity):""}
      {detailed&&tag.billableQuantity!==null?" · "+t("subBillable")+": "+number(tag.billableQuantity):""}
      {" · "+cost(tag.ratedPau)}
    </Paragraph>)}
    {reported&&<Paragraph fontSize={14}>{detailed||day.tags.length?"":day.date+" · "}{reported}</Paragraph>}
    {day.usageEvent&&day.usageEvent.feePau!==null&&<Paragraph fontSize={14}>{t("subDayFee")}: {number(day.usageEvent.feePau)} PAU</Paragraph>}
    {!!day.usageEvent?.latePau&&<Paragraph fontSize={14}>{t("subLate")}: {number(day.usageEvent.latePau)} PAU</Paragraph>}
  </>;
}
