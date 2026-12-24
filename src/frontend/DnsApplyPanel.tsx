import React,{useState} from "react";
import {Paragraph,YStack} from "tamagui";
import * as api from "./api";
import {recordNames,titles} from "./DnsRecordsPanel";
import {Language,TextKey,translate} from "./i18n";
import type {Section} from "./PortalNavigation";
import type {Perform} from "./useAutoLoad";
import {Action,Actions,Card,Muted,useColors} from "./ui";

const kinds:Record<api.DnsChangeKind,TextKey>={create:"dnsKindCreate",add_value:"dnsKindAdd",replace:"dnsKindReplace",remove:"dnsKindRemove",
  satisfied:"dnsKindSatisfied",manual:"dnsKindManual",blocked:"dnsKindBlocked"};
const blocks:Record<api.DnsPlanBlock,TextKey>={name_servers_mismatch:"dnsBlockedMismatch",name_servers_unverified:"dnsBlockedUnverified",
  delegated:"dnsBlockedDelegated"};
const outcomes:Record<Exclude<api.DnsOperationState,"pending"|"applying">,TextKey>={applied:"dnsOpApplied",partially_applied:"dnsOpPartial",
  conflict:"dnsOpConflict",failed:"dnsOpFailed",uncertain:"dnsOpUncertain",cancelled:"dnsOpCancelled"};
const results:Record<api.DnsChangeState,TextKey>={applied:"dnsResultApplied",conflict:"dnsResultConflict",failed:"dnsResultFailed",
  uncertain:"dnsResultUncertain",cancelled:"dnsResultCancelled"};
const mono={whiteSpace:"pre-wrap",wordBreak:"break-all",fontFamily:"monospace"} as const;
const writes=(x:api.DnsChange)=>x.kind==="create"||x.kind==="add_value"||x.kind==="replace"||x.kind==="remove";
const running=(x:api.DnsOperation)=>x.state==="pending"||x.state==="applying";
const polls=40,interval=1500;

function Values({title,values}:{title:string;values:string[]}){
  const c=useColors();
  return values.length?<YStack gap="$1">
    <Paragraph fontSize={13} fontWeight="600">{title}</Paragraph>
    {values.map((value,i)=><Paragraph key={i} fontSize={13} lineHeight={20} selectable color={c.muted as never} style={mono}>{value}</Paragraph>)}
  </YStack>:null;
}

/** Preview, explicit approval of every change to an existing value, one confirmation, then the outcome. */
export function DnsApplyPanel({domain,providers,language,busy,perform,onApplied,onSelect}:{
  domain:api.Domain;providers:api.DnsConnections;language:Language;busy:boolean;perform:Perform;
  onApplied:()=>Promise<void>;onSelect:(section:Section)=>void;
}){
  const [plan,setPlan]=useState<api.DnsPlan|null>(null);
  const [approved,setApproved]=useState<string[]>([]);
  const [operation,setOperation]=useState<api.DnsOperation|null>(null);
  const t=(key:TextKey)=>translate(language,key);
  const c=useColors();
  const connection=providers.connections.find(x=>x.status==="active"&&(domain.name===x.zoneName||domain.name.endsWith("."+x.zoneName)));
  const named=(x:api.DnsChange)=>recordNames[x.purpose]||t("itemOwnershipRecord");
  const preview=()=>void perform(async()=>{
    setPlan(null);setOperation(null);setApproved([]);
    setPlan(await api.previewDnsChanges(domain.id,connection!.id));
  },true);
  const apply=()=>{
    if(!plan)return;
    const id=plan.id,chosen=approved;
    void perform(async()=>{
      setPlan(null);
      let current=await api.applyDnsPlan(domain.id,id,chosen);
      setOperation(current);
      for(let attempt=0;attempt<polls&&running(current);attempt++){
        await new Promise(resolve=>setTimeout(resolve,interval));
        current=await api.readDnsOperation(domain.id,current.id);
        setOperation(current);
      }
      // The records show what is published now.
      if(!running(current))await onApplied();
    },true);
  };
  const selected=plan?.changes.filter(x=>writes(x)&&(!x.requiresApproval||approved.includes(x.id)))??[];

  return <Card testID="dns-apply" gap="$3">
    <Paragraph fontWeight="700">{t("dnsApplyTitle")}</Paragraph>
    {providers.simulated&&<Paragraph fontWeight="700" color={c.warn as never}>{t("dnsSimulated")}</Paragraph>}
    {!connection?<>
      <Muted>{t("dnsApplyNoConnection")}</Muted>
      <Action disabled={busy} onPress={()=>onSelect("dnsConnections")}>{t("openDnsConnections")}</Action>
    </>:<>
      {!plan&&<Action disabled={busy} onPress={preview}>{t("dnsPreview")}</Action>}
      {plan&&<YStack gap="$3">
        <Muted>{t("dnsPreviewIntro")}</Muted>
        {plan.blocked&&<Paragraph accessibilityRole="alert" color={c.warn as never}>{t(blocks[plan.blocked])}</Paragraph>}
        {plan.changes.map(change=><YStack key={change.id} gap="$1" paddingTop="$2" borderTopWidth={1} borderColor={c.border as never}>
          <Paragraph fontSize={14} fontWeight="700" style={{wordBreak:"break-all"}}>{t(titles[change.purpose])} · {change.type} · {change.name}</Paragraph>
          <Paragraph fontSize={14}>{t(kinds[change.kind])}</Paragraph>
          {change.kind!=="satisfied"&&<Values title={t("dnsCurrentValue")} values={change.current}/>}
          <Values title={t("dnsNewValue")} values={change.add}/>
          {writes(change)&&change.requiresApproval&&<Action disabled={busy} pressed={approved.includes(change.id)}
            onPress={()=>setApproved(approved.includes(change.id)?approved.filter(x=>x!==change.id):[...approved,change.id])}>
            {(approved.includes(change.id)?"☑ ":"☐ ")+t("dnsApprove")+" "+named(change)}</Action>}
        </YStack>)}
        {!plan.changes.some(writes)&&<Paragraph>{t("dnsNothingToApply")}</Paragraph>}
        <Actions>
          <Action kind="primary" disabled={busy||!!plan.blocked||!selected.length} onPress={apply}>{t("dnsConfirmApply")}</Action>
          <Action disabled={busy} onPress={()=>setPlan(null)}>{t("cancel")}</Action>
        </Actions>
      </YStack>}
      {operation&&<YStack gap="$2" aria-live="polite">
        <Paragraph fontWeight="700">{operation.state==="pending"||operation.state==="applying"?t(busy?"dnsApplying":"dnsStillApplying"):t(outcomes[operation.state])}</Paragraph>
        {operation.results.map(result=><YStack key={result.changeId} gap="$1">
          <Paragraph fontSize={14} style={{wordBreak:"break-all"}} color={(result.state==="applied"?c.good:c.warn) as never}>
            {result.state==="applied"?"✓ ":"! "}{result.name} · {t(results[result.state])}</Paragraph>
          {result.state==="applied"&&<Values title={t("dnsPreviousValue")} values={result.removed}/>}
        </YStack>)}
      </YStack>}
    </>}
  </Card>;
}
