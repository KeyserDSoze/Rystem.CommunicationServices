import React,{useEffect,useState} from "react";
import {H2,Paragraph,YStack} from "tamagui";
import * as api from "./api";
import {errorKey} from "./errors";
import {DnsApplyPanel} from "./DnsApplyPanel";
import {DnsRecordsPanel,recordNames} from "./DnsRecordsPanel";
import {Language,TextKey,translate} from "./i18n";
import type {Section} from "./PortalNavigation";
import {Action,Actions,Card,Muted,useColors,useWide} from "./ui";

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

// "Ready" rests on proofs that a worker of the host renews, and the host may have it switched off.
function RefreshWarning({language,color}:{language:Language;color:string}){
  const [message,setMessage]=useState<TextKey|null>(null);
  useEffect(()=>{
    let live=true;
    api.readReadiness().then(
      value=>{if(live&&value.checks.some(x=>x.code==="dns_proof"&&x.reason==="refresh_disabled"))setMessage("setupRefreshOff");},
      failure=>{if(live&&failure instanceof api.ApiFailure&&failure.status===429)setMessage(errorKey(failure));});
    return ()=>{live=false;};
  },[]);
  return message&&<Paragraph fontSize={14} color={color as never}>{translate(language,message)}</Paragraph>;
}

/** The guided setup of one domain. Every step is read from the server; nothing is kept in the browser. */
export function DomainSetupPanel({domain,language,dark,busy,perform,onBack,onSelect}:{
  domain:api.Domain;language:Language;dark:boolean;busy:boolean;
  perform:(action:()=>Promise<void>,authenticated?:boolean)=>Promise<void>;
  onBack:()=>void;onSelect:(section:Section)=>void;
}){
  const [view,setView]=useState<api.DnsView|null>(null);
  const [sender,setSender]=useState(false);
  const [providers,setProviders]=useState<api.DnsConnections|null>(null);
  const [problem,setProblem]=useState<api.ApiFailure|null>(null);
  const t=(key:TextKey)=>translate(language,key);
  const c=useColors();
  const wide=useWide();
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
      const direct=checked.records.filter(x=>x.purpose!=="ownership"&&x.purpose!=="dkim"&&x.purpose!=="inbound"&&x.purpose!=="client_discovery");
      if(checked.transport==="direct"&&direct.some(x=>x.purpose==="return_path")&&direct.every(x=>x.check?.status==="published")){
        // Sending is accepted at once rather than at the next scheduled check, which also covers a failure here.
        try{await api.checkSenderReadiness(domain.id);}
        catch(failure){if(!(failure instanceof api.ApiFailure)||failure.status===401)throw failure;}
      }
    }finally{if(recorded)await reload(checked);}
  };
  const load=async()=>{
    setView(await api.readDnsRecords(domain.id));
    setSender(await hasSender(domain.id));
    // Without the answer the records are still added by hand.
    try{setProviders(await api.listDnsConnections());}
    catch(failure){if(failure instanceof api.ApiFailure&&failure.status===401)throw failure;}
    await check();
  };
  useEffect(()=>{run(load);},[]);

  const createKey=()=>run(async()=>{await api.createDkimKey(domain);await reload(view);});
  const activate=(id:string)=>run(async()=>{
    const key=(await api.listDkimKeys(domain)).find(x=>x.id===id);
    if(key)await api.activateDkimKey(domain,key,null);
    await reload(view);
  });
  const saveInclude=(include:string|null)=>run(async()=>setView(keepChecks(await api.saveSpfInclude(domain.id,include),view)));

  const header=<YStack gap="$2">
    <YStack marginLeft={-8}><Action kind="quiet" label={t("setupBack")} disabled={busy} onPress={onBack}>{"← "+t("setupBack")}</Action></YStack>
    <H2 fontSize={22} lineHeight={30} fontWeight="700" style={{wordBreak:"break-all"}}>{domain.name}</H2>
  </YStack>;
  if(!view)return <YStack gap="$3">{header}<Paragraph>{t("checking")}</Paragraph>
    {!busy&&<Action onPress={()=>run(load)}>{t("retry")}</Action>}</YStack>;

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
  // Direct delivery refuses a domain that lacks one of its required records.
  done.ready=order.slice(0,-1).every(id=>done[id])&&view.transport!==null&&(view.transport!=="direct"||
    view.records.every(x=>x.purpose==="ownership"||x.purpose==="inbound"||x.requirement!=="required"||x.check?.status==="published"));
  const current=order.find(id=>!done[id]);

  // What the last check found wrong, and what it could not tell.
  const wrong=(x:api.DnsRecord)=>!!x.check&&x.check.status!=="published"&&x.check.status!=="unavailable";
  const unknown=(x:api.DnsRecord)=>!x.check||x.check.status==="unavailable";
  const named=(records:api.DnsRecord[])=>[...new Set(records.map(x=>recordNames[x.purpose]||t("itemOwnershipRecord")))];
  // Records that only spare typing into a mail program are not something the domain is missing.
  const published=view.records.filter(x=>x.purpose!=="ownership"&&x.purpose!=="client_discovery");
  const toComplete=named(published.filter(wrong)),toCheck=named(published.filter(unknown));
  // Only where mail leaves without them; direct delivery requires them.
  const trust=named(published.filter(x=>wrong(x)&&x.requirement==="recommended")).filter(x=>x==="SPF"||x==="DMARC");
  const missing=[
    ...(done.ownership?named(view.records.filter(x=>x.purpose==="ownership"&&wrong(x))):[t("itemOwnership")]),
    ...(done.key?[]:[t("itemKey")]),
    ...toComplete,
    ...(done.key&&!done.activate?[t("itemSigning")]:[]),
    ...(done.sender?[]:[t("itemSender")]),
    ...(view.transport===null?[t("itemDelivery")]:[])
  ];
  const headline=missing.length?t("summaryMissing")+" "+missing.join(", "):t(view.records.some(unknown)?"summaryUnchecked":"summaryPublished");

  // The one thing to do next: the first step that blocks, otherwise the records still missing.
  const next=():{text:string;button?:React.ReactNode;check?:boolean}|null=>{
    const act=(label:TextKey,onPress:()=>void)=><Action kind="primary" disabled={busy} onPress={onPress}>{t(label)}</Action>;
    if(!view.enabled)return null;
    if(current==="ownership")return {text:t("setupHelpOwnership"),check:true};
    if(current==="key")return view.dkim==="disabled"?{text:t("setupDkimOff")}:{text:t("setupHelpKey"),button:act("setupCreateKey",createKey)};
    if(current==="records")return {text:t("setupHelpRecords"),check:true};
    // Replacing a key in use needs the confirmation of the DKIM key list.
    if(current==="activate")return !active&&pendingPublished?{text:t("setupHelpActivate"),button:act("setupActivate",()=>activate(pendingPublished.key!.id))}:
      {text:t("setupHelpActivateWait"),check:true};
    if(current==="sender")return {text:t("setupHelpSender"),button:act("openSenders",()=>onSelect("senders"))};
    if(current==="ready")return {text:t("setupHelpDelivery"),button:act("openDelivery",()=>onSelect("delivery"))};
    // The proof is recorded, but its record is gone from DNS: it is needed again at the next renewal.
    if(view.records.some(x=>x.purpose==="ownership"&&wrong(x)))return {text:t("setupHelpOwnership"),check:true};
    if(!toComplete.length)return null;
    const list=toComplete.length>1?toComplete.slice(0,-1).join(", ")+" "+t("and")+" "+toComplete[toComplete.length-1]:toComplete[0];
    return {text:t(toComplete.length>1?"nextPublishMany":"nextPublishOne").replace("{list}",list),check:true};
  };
  const step=next();
  const trouble=problem&&(problem.status===429?t("dnsRetryIn")+" "+(problem.retryAfter??60)+" "+t("dnsSeconds"):
    t(problem.status===409?"versionConflict":"dnsCheckFailed"));
  const incomplete=(id:StepId)=>id==="records"&&done.records&&(toComplete.length>0||toCheck.length>0);
  const status=(id:StepId):{text:string;color:string}=>{
    if(incomplete(id))return toComplete.length?{text:"! "+t("stepToComplete")+" "+toComplete.join(", "),color:c.warn}:
      {text:"? "+t("stepToCheck")+" "+toCheck.join(", "),color:c.warn};
    if(done[id])return {text:"✓ "+t("stepDone"),color:c.good};
    return id===current&&view.enabled?{text:"● "+t("stepCurrent"),color:c.accent}:{text:"○ "+t("stepBlocked"),color:c.muted};
  };

  return <YStack gap="$3">
    {header}
    {!view.enabled&&<Paragraph accessibilityRole="alert">{t("setupDomainDisabled")}</Paragraph>}
    <Card testID="dns-summary" borderColor={c.accent as never} borderWidth={2}>
      <Paragraph fontSize={17} lineHeight={24} fontWeight="700">{headline}</Paragraph>
      {done.ready&&<YStack testID="setup-ready" gap="$1">
        <Paragraph fontWeight="700" color={c.good as never}>✓ {t("setupStepReady")}</Paragraph>
        <Muted>{t("setupReadyHelp")}</Muted>
        <RefreshWarning language={language} color={c.warn}/>
      </YStack>}
      {step&&<Paragraph fontSize={15} lineHeight={22}><Paragraph fontSize={15} fontWeight="700">{t("summaryNext")}</Paragraph> {step.text}</Paragraph>}
      {trust.length>0&&<Muted>{t("summaryTrust")}</Muted>}
      <Actions>
        {step?.button}
        <Action kind={step?.check?"primary":"secondary"} disabled={busy} onPress={()=>run(check)}>{t("checkAgain")}</Action>
        {view.checkedAt&&<Muted testID="dns-checked-at">{t("dnsLastChecked")} {new Date(view.checkedAt).toLocaleString(language)}</Muted>}
      </Actions>
      {trouble&&<Paragraph testID="dns-check-problem" accessibilityRole="alert" color={c.warn as never}>{trouble}</Paragraph>}
    </Card>
    <Muted>{t("setupIntro")}</Muted>
    <Card gap={0} padding="$2">
      {order.map((id,index)=>{
        const state=status(id),here=id===current&&view.enabled;
        return <YStack key={id} testID={"setup-step-"+id} aria-current={here?"step":undefined} paddingHorizontal="$2" paddingVertical={7}
          borderRadius={8} backgroundColor={(here?c.tint:"transparent") as never}>
          <YStack {...(wide?{flexDirection:"row",justifyContent:"space-between",alignItems:"center",gap:"$3"}:{})}>
            <Paragraph fontSize={14} lineHeight={20} fontWeight={here?"700":"400"} flexShrink={1}>{index+1}. {t(titles[id])}</Paragraph>
            <Paragraph fontSize={13} lineHeight={20} fontWeight="600" color={state.color as never}>{state.text}</Paragraph>
          </YStack>
          {!done[id]&&id===order[order.indexOf(current!)+1]&&<Muted>{t("stepWaiting")}</Muted>}
        </YStack>;
      })}
    </Card>
    {view.enabled&&providers?.enabled&&<DnsApplyPanel domain={domain} providers={providers} language={language} busy={busy} perform={perform}
      onApplied={check} onSelect={onSelect}/>}
    <DnsRecordsPanel view={view} language={language} dark={dark} busy={busy} onSaveInclude={saveInclude} onDelivery={()=>onSelect("delivery")}/>
  </YStack>;
}
