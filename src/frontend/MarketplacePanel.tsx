import React,{useState} from "react";
import {Paragraph,YStack} from "tamagui";
import {Action,Card,Muted,useColors} from "./ui";
import {useAutoLoad,Perform} from "./useAutoLoad";
import * as api from "./api";
import {Language,TextKey,translate} from "./i18n";
import {stateNames} from "./SubscriptionPanel";
import {UsageDayLines,usageText} from "./usageCost";

/** Every purchase, and what is stuck between this platform and the billing service. For the platform operator. */
export function MarketplacePanel({language,busy,perform}:{language:Language;busy:boolean;perform:Perform}){
  const t=(key:TextKey)=>translate(language,key);
  const c=useColors();
  const [items,setItems]=useState<api.ListedSubscription[]|null>(null);
  const load=async()=>{setItems(null);setItems(await api.listSubscriptions());};
  useAutoLoad(busy,perform,load);
  const when=(x:string)=>new Date(x).toLocaleString(language);
  const {number,meterName,cost}=usageText(language);
  const failure=(text:TextKey,code:string|null)=>code&&<Paragraph color={c.bad as never}>{t(text)} ({code})</Paragraph>;
  return <YStack gap="$3">
    <Action disabled={busy} onPress={()=>void perform(load,true)}>{t("mktLoad")}</Action>
    {items?.length===0&&<Paragraph>{t("mktNone")}</Paragraph>}
    {items?.map(x=><Card key={x.subscriptionId}>
      <Paragraph fontWeight="700">{x.organizationName??t("mktNoOrganization")}</Paragraph>
      <Muted>{x.subscriptionId}</Muted>
      <Paragraph>{t("subStatus")}: {t(stateNames[x.state])}{x.planId?" · "+t("subPlan")+": "+x.planId:""}{x.isTest?" · "+t("subTest"):""}</Paragraph>
      {x.problem==="missing_activated_by"&&<Paragraph color={c.bad as never}>{t("mktNoBuyer")}</Paragraph>}
      {failure("mktConfirmError",x.confirmError)}
      {failure("mktStatusError",x.statusError)}
      {failure("mktReportError",x.reportError)}
      {failure("mktUsageError",x.usageReadError)}
      {x.pending.map(p=><Paragraph key={p.meter}>
        {p.meter==="email"?t("mktWaiting"):meterName(p.meter,null)+" "+t("mktWaitingOther")}: {number(p.units)}
        {p.oldestAt?" · "+t("mktOldest")+" "+when(p.oldestAt):""}</Paragraph>)}
      {x.lost.map(p=><Paragraph key={p.meter} color={c.bad as never}>
        {p.meter==="email"?t("mktLost"):meterName(p.meter,null)+" "+t("mktLostOther")}: {number(p.units)}
        {p.oldestAt?" · "+t("mktOldest")+" "+when(p.oldestAt):""}</Paragraph>)}
      {x.state!=="unsubscribed"&&x.statusError!=="license_not_found"&&x.allowances.map(a=><Paragraph key={a.tagCode}>
        {a.tagCode}: {t("subBillable")}: {number(a.billableQuantity)} · {t("subRemaining")}: {number(a.remainingQuantity)}</Paragraph>)}
      {x.days.length===0&&<Paragraph>{cost(null)}</Paragraph>}
      {x.days.map(d=><UsageDayLines key={d.date} language={language} day={d} tagName={tag=>tag.tagCode} detailed={false}/>)}
      {x.statusCheckedAt&&<Muted>{t("mktChecked")}: {when(x.statusCheckedAt)}</Muted>}
    </Card>)}
  </YStack>;
}
