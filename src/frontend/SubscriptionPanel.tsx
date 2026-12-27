import React,{useState} from "react";
import {Paragraph,YStack} from "tamagui";
import {Action,Card,Muted,Subtitle} from "./ui";
import {useAutoLoad,Perform} from "./useAutoLoad";
import * as api from "./api";
import {Language,TextKey} from "./i18n";
import {UsageDayLines,usageText} from "./usageCost";

export const stateNames:Record<api.SubscriptionState,TextKey>={pending:"subPending",active:"subActive",suspended:"subSuspended",unsubscribed:"subUnsubscribed"};
const stateHelp:Partial<Record<api.SubscriptionState,TextKey>>={pending:"subPendingHelp",suspended:"subSuspendedHelp",unsubscribed:"subUnsubscribedHelp"};

/** The plan of the organization, what was counted and what the billing service says it costs. No amounts of money. */
export function SubscriptionPanel({language,busy,perform}:{language:Language;busy:boolean;perform:Perform}){
  const {t,number,meterName,cost}=usageText(language);
  const [value,setValue]=useState<api.Subscription|null>(null);
  const load=async()=>{setValue(null);setValue(await api.readSubscription());};
  useAutoLoad(busy,perform,load);
  // The billing service's dates are UTC dates.
  const day=(x:string)=>new Date(x).toLocaleDateString(language,{timeZone:"UTC"});
  const when=(x:string)=>new Date(x).toLocaleString(language);
  const figure=(label:TextKey,x:number)=><Paragraph>{t(label)}: {number(x)}</Paragraph>;
  const help=value&&stateHelp[value.state];
  // The billing service has no bundle for this plan: what it said of the previous one no longer holds.
  const stale=value?.statusError==="license_not_found";
  // Its status is read no more after a cancellation.
  const ended=value?.state==="unsubscribed";
  const fee=stale?null:value?.fee;
  // With one service its figures are those above.
  const byService=value&&new Set(value.services.map(x=>x.serviceId)).size>1?value.services:[];
  return <YStack gap="$3">
    <Action disabled={busy} onPress={()=>void perform(load,true)}>{t("subLoad")}</Action>
    {value&&<>
      <Card>
        <Paragraph fontSize={16} fontWeight="700">{t("subStatus")}: {t(stateNames[value.state])}</Paragraph>
        {help&&<Paragraph>{t(help)}</Paragraph>}
        {value.planId&&<Paragraph>{t("subPlan")}: {value.planId}</Paragraph>}
        {value.seats!==null&&figure("subSeats",value.seats)}
        {value.termStart&&value.termEnd&&<Paragraph>{t("subTerm")}: {day(value.termStart)} – {day(value.termEnd)}</Paragraph>}
        {value.isTest&&<Muted>{t("subTest")}</Muted>}
        {value.isFreeTrial&&<Muted>{t("subTrial")}</Muted>}
      </Card>
      {fee&&fee.monthlyPau!==null&&<Card testID="subscription-fee">
        <Subtitle>{t("subFee")}</Subtitle>
        <Paragraph fontSize={16} fontWeight="700">{t("subFee")}: {number(fee.monthlyPau)} PAU</Paragraph>
        {fee.accruedPau!==null&&value.state!=="unsubscribed"&&<Paragraph>{t("subFeeAccrued")}: {number(fee.accruedPau)} PAU</Paragraph>}
        {fee.periodStart&&fee.periodEnd&&<Paragraph>{t("subFeePeriod")}: {day(fee.periodStart)} – {day(fee.periodEnd)}</Paragraph>}
        {fee.monthlyPau>0&&fee.accrual==="upfront_subscription_month"&&<Muted>{t("subFeeUpfront")}</Muted>}
        {fee.monthlyPau>0&&fee.accrual==="daily_prorated"&&<Muted>{t("subFeeDaily")}</Muted>}
        {/* The status of a cancelled subscription is read no more: what it says was charged is out of date. */}
        {value.billed===false?<Paragraph>{t("subFeeNotBilled")}</Paragraph>:<Muted>{t(value.state==="unsubscribed"?"subFeeEnded":"subFeeWhen")}</Muted>}
      </Card>}
      {value.meters.map(x=><Card key={x.tagCode??x.meter}>
        <Subtitle>{meterName(x.meter,x.tagCode)}</Subtitle>
        {x.allowance&&ended?<Muted>{t("subEndedFigures")}</Muted>:x.allowance&&!stale?<>
          {x.allowance.periodStart&&x.allowance.periodEnd&&
            <Paragraph>{t("subPeriod")}: {day(x.allowance.periodStart)} – {day(x.allowance.periodEnd)}</Paragraph>}
          {figure("subIncluded",x.allowance.includedQuantity)}
          {figure("subUsed",x.allowance.usedQuantity)}
          {figure("subRemaining",x.allowance.remainingQuantity)}
          {figure("subBillable",x.allowance.billableQuantity)}
          {value.statusCheckedAt&&<Muted>{t("subFigures")}: {when(value.statusCheckedAt)}</Muted>}
        </>:<Muted>{t(value.statusCheckedAt&&!stale?"subNoIncluded":"subNoAllowance")}</Muted>}
        {figure(x.allowance?.periodStart||value.termStart?"subReported":"subReportedSoFar",x.reportedUnits)}
        {figure("subWaiting",x.pendingUnits)}
        {x.meter==="email"&&<Muted>{t("subCounting")}</Muted>}
      </Card>)}
      {byService.length>0&&<Card testID="usage-by-service" gap="$2">
        <Subtitle>{t("subByService")}</Subtitle>
        {[...new Set(byService.map(x=>x.meter))].map(meter=><YStack key={meter}>
          {new Set(byService.map(x=>x.meter)).size>1&&<Paragraph fontWeight="700">{meterName(meter,null)}</Paragraph>}
          {byService.filter(x=>x.meter===meter).map(x=><Paragraph key={x.serviceId}>
            {(x.archived?t("svcArchivedName").replace("%s",x.name):x.name)+": "+number(x.units)}</Paragraph>)}
        </YStack>)}
        <Muted>{t("subByServiceHelp")}</Muted>
      </Card>}
      <Card>
        <Subtitle>{t("subCostTitle")}</Subtitle>
        <Muted>{t("subCostHelp")}</Muted>
        {value.billed===false&&<Paragraph>{t("subNotBilled")}</Paragraph>}
        {value.usageReadAt&&<Muted>{t("subFigures")}: {when(value.usageReadAt)}</Muted>}
        {value.days.length===0&&<Paragraph>{t("subNoCost")}</Paragraph>}
        {value.days.map(x=><YStack key={x.date} gap="$1">
          <Paragraph fontWeight="700">{day(x.date)}</Paragraph>
          <UsageDayLines language={language} day={x} tagName={tag=>meterName(tag.meter,tag.tagCode)} detailed/>
        </YStack>)}
        <Muted>{t("subPrices")}</Muted>
      </Card>
      {value.reports.length>0&&<Card>
        <Subtitle>{t("subReports")}</Subtitle>
        {value.reports.map((x,index)=><Paragraph key={index} fontSize={14}>
          {when(x.createdAt)} · {number(x.quantity)}{value.meters.length>1?" "+meterName(x.meter,x.tagCode):""} · {t(x.reportedAt?"subReportSent":x.lost?"subReportLost":x.error?"subReportFailed":"subReportWaiting")}{x.lost?"":" · "+cost(x.rating?.ratedPau)}
        </Paragraph>)}
      </Card>}
    </>}
  </YStack>;
}
