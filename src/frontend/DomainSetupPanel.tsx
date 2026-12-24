import React,{useEffect,useState} from "react";
import {Button,H3,Paragraph,XStack,YStack} from "tamagui";
import * as api from "./api";
import {DnsRecordsPanel,tones} from "./DnsRecordsPanel";
import {Language,TextKey,translate} from "./i18n";
import type {Section} from "./PortalNavigation";

type StepId="ownership"|"key"|"records"|"activate"|"sender"|"ready";
const titles:Record<StepId,TextKey>={ownership:"setupStepOwnership",key:"setupStepKey",records:"setupStepRecords",
  activate:"setupStepActivate",sender:"setupStepSender",ready:"setupStepReady"};

// A check answers about the records it read; keep that answer for the records that did not change.
const keepChecks=(fresh:api.DnsView,previous:api.DnsView|null):api.DnsView=>previous?{...fresh,checkedAt:previous.checkedAt,
  records:fresh.records.map(record=>({...record,check:previous.records.find(x=>x.id===record.id&&x.value===record.value)?.check??null}))}:fresh;

async function hasSender(domainId:string):Promise<boolean>{
  let after:string|undefined;
  for(let page=0;page<20;page++){
    const items=await api.listSenders(after);
    if(items.some(x=>x.enabled&&x.domainId===domainId))return true;
    if(items.length<50)break;
    after=items[items.length-1].id;
  }
  return false;
}

/** The guided setup of one domain. Every step is read from the server; nothing is kept in the browser. */
export function DomainSetupPanel({domain,language,dark,busy,perform,onBack,onSelect}:{
  domain:api.Domain;language:Language;dark:boolean;busy:boolean;
  perform:(action:()=>Promise<void>,authenticated?:boolean)=>Promise<void>;
  onBack:()=>void;onSelect:(section:Section)=>void;
}){
  const [view,setView]=useState<api.DnsView|null>(null);
  const [sender,setSender]=useState(false);
  const [refreshOff,setRefreshOff]=useState(false);
  const [problem,setProblem]=useState<api.ApiFailure|null>(null);
  const t=(key:TextKey)=>translate(language,key);
  const run=(work:()=>Promise<void>)=>void perform(work,true);

  const reload=async(previous:api.DnsView|null)=>setView(keepChecks(await api.readDnsRecords(domain.id),previous));

  // The check only reads. Proofs are then recorded with the existing domain and DKIM verifications.
  const check=async()=>{
    setProblem(null);
    let checked:api.DnsView;
    try{checked=await api.checkDnsRecords(domain.id);}
    catch(failure){
      if(failure instanceof api.ApiFailure&&failure.status!==401&&failure.status!==403&&failure.status!==404){setProblem(failure);return;}
      throw failure;
    }
    setView(checked);
    let recorded=false;
    try{
      if(!checked.verified&&checked.records.some(x=>x.purpose==="ownership"&&x.check?.status==="published")){
        recorded=true;
        await api.verifyDomain(domain.id);
      }
      const published=checked.records.filter(x=>x.check?.status==="published"&&x.key&&!x.key.publicationVerified&&x.key.status!=="retiring");
      if(published.length){
        const keys=await api.listDkimKeys(domain);
        for(const key of keys.filter(k=>published.some(x=>x.key?.id===k.id))){recorded=true;await api.verifyDkimKey(domain,key);}
      }
    }finally{if(recorded)await reload(checked);}
  };
  const load=async()=>{
    setView(await api.readDnsRecords(domain.id));
    setSender(await hasSender(domain.id));
    await check();
    setRefreshOff((await api.readReadiness()).checks.some(x=>x.code==="dns_proof"&&x.reason==="refresh_disabled"));
  };
  useEffect(()=>{run(load);},[]);

  const createKey=()=>run(async()=>{await api.createDkimKey(domain);await reload(view);});
  const activate=(id:string)=>run(async()=>{
    const key=(await api.listDkimKeys(domain)).find(x=>x.id===id);
    if(key)await api.activateDkimKey(domain,key,null);
    await reload(view);
  });
  const saveInclude=(include:string|null)=>run(async()=>setView(keepChecks(await api.saveSpfInclude(domain.id,include),view)));

  const header=<XStack flexWrap="wrap" alignItems="center" gap="$2">
    <Button size="$3" disabled={busy} onPress={onBack}>{t("setupBack")}</Button>
    <H3 size="$6" flexShrink={1} style={{wordBreak:"break-all"}}>{domain.name}</H3>
  </XStack>;
  if(!view)return <YStack gap="$3">{header}<Paragraph>{t("checking")}</Paragraph>
    {!busy&&<Button onPress={()=>run(load)}>{t("retry")}</Button>}</YStack>;

  const keys=view.records.filter(x=>x.key);
  const active=keys.find(x=>x.key?.status==="active");
  const pendingPublished=keys.find(x=>x.key?.status==="pending"&&x.key.publicationVerified);
  const done:Record<StepId,boolean>={
    ownership:view.verified,
    key:keys.some(x=>x.key?.status!=="retiring"),
    records:view.verified&&keys.some(x=>x.key?.publicationVerified),
    activate:!!active?.key?.publicationVerified,
    sender,
    ready:false
  };
  const order=Object.keys(titles) as StepId[];
  done.ready=order.slice(0,-1).every(id=>done[id])&&view.transport!==null;
  const current=order.find(id=>!done[id]);
  const missing=view.records.filter(x=>x.requirement==="recommended"&&!x.key&&x.check&&x.check.status!=="published")
    .map(x=>x.purpose.toUpperCase());

  const action=(id:StepId)=>{
    if(id==="ownership")return <Paragraph>{t("setupHelpOwnership")}</Paragraph>;
    if(id==="key")return view.dkim==="disabled"?<Paragraph>{t("setupDkimOff")}</Paragraph>:
      <><Paragraph>{t("setupHelpKey")}</Paragraph><Button disabled={busy} onPress={createKey}>{t("setupCreateKey")}</Button></>;
    if(id==="records")return <Paragraph>{t("setupHelpRecords")}</Paragraph>;
    if(id==="activate"){
      // Replacing a key in use needs the confirmation of the DKIM key list.
      if(active)return <Paragraph>{t("setupHelpActivateWait")}</Paragraph>;
      return pendingPublished?<><Paragraph>{t("setupHelpActivate")}</Paragraph>
        <Button disabled={busy} onPress={()=>activate(pendingPublished.key!.id)}>{t("setupActivate")}</Button></>:
        <Paragraph>{t("setupHelpActivateWait")}</Paragraph>;
    }
    if(id==="sender")return <><Paragraph>{t("setupHelpSender")}</Paragraph>
      <Button disabled={busy} onPress={()=>onSelect("senders")}>{t("openSenders")}</Button></>;
    return <><Paragraph>{t("setupHelpDelivery")}</Paragraph>
      <Button disabled={busy} onPress={()=>onSelect("delivery")}>{t("openDelivery")}</Button></>;
  };

  return <YStack gap="$3">
    {header}
    <Paragraph>{t("setupIntro")}</Paragraph>
    {!view.enabled&&<Paragraph accessibilityRole="alert">{t("setupDomainDisabled")}</Paragraph>}
    <YStack gap="$2">{order.map((id,index)=>{
      const state=done[id]?"done":id===current&&view.enabled?"current":"blocked";
      return <YStack key={id} testID={"setup-step-"+id} borderWidth={state==="current"?2:1} borderColor="$borderColor" borderRadius="$4" padding="$3" gap="$2">
        <XStack flexWrap="wrap" justifyContent="space-between" gap="$2">
          <Paragraph fontWeight="600" flexShrink={1}>{index+1}. {t(titles[id])}</Paragraph>
          <Paragraph size="$2" {...(state==="done"?{color:tones(dark).good}:{})}>
            {state==="done"?"✓ "+t("stepDone"):state==="current"?"● "+t("stepCurrent"):"○ "+t("stepBlocked")}</Paragraph>
        </XStack>
        {state==="blocked"&&id===order[order.indexOf(current!)+1]&&<Paragraph size="$2">{t("stepWaiting")}</Paragraph>}
        {state==="current"&&action(id)}
        {id==="records"&&missing.length>0&&<Paragraph size="$2" color={tones(dark).warn}>{t("setupMissingRecommended")} {missing.join(", ")}</Paragraph>}
      </YStack>;
    })}</YStack>
    {done.ready&&<YStack testID="setup-ready" borderWidth={2} borderColor={tones(dark).good} borderRadius="$4" padding="$3" gap="$2">
      <Paragraph fontWeight="700" color={tones(dark).good}>✓ {t("setupStepReady")}</Paragraph>
      <Paragraph>{t("setupReadyHelp")}</Paragraph>
      {missing.length>0&&<Paragraph>{t("setupReadyRecommended")}</Paragraph>}
      {refreshOff&&<Paragraph>{t("setupRefreshOff")}</Paragraph>}
    </YStack>}
    <DnsRecordsPanel view={view} language={language} dark={dark} busy={busy} problem={problem}
      onCheck={()=>run(check)} onSaveInclude={saveInclude} onDelivery={()=>onSelect("delivery")}/>
  </YStack>;
}
