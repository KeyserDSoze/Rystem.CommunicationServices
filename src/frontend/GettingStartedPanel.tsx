import React,{useCallback,useEffect,useRef,useState} from "react";
import {Button,Paragraph,XStack,YStack} from "tamagui";
import * as api from "./api";
import {Language,TextKey,translate} from "./i18n";
import {errorKey} from "./errors";
import {CopyField} from "./CopyField";
import {Section} from "./PortalNavigation";

type Code=api.ReadinessCode;
type Link={section:Section;label:TextKey};
const links:Partial<Record<Section,TextKey>>={domains:"openDomains",senders:"openSenders",keys:"openKeys",delivery:"openDelivery",suppressions:"openSuppressions"};
const names:Record<Code,TextKey>={domain_verified:"checkDomain",dns_proof:"checkProof",dkim_active:"checkDkim",sender_enabled:"checkSender",
 api_key:"checkKey",transport:"checkTransport",queue:"checkQueue",retention:"checkRetention",public_api:"checkPublicApi",test_message:"checkTest"};

// What to say for a check that is not ok, and where it can be solved. No place means the platform operator.
function advice(check:api.ReadinessCheck):{text:TextKey;section?:Section}|null{
 switch(check.reason){
   case "no_domain": return {text:"reasonNoDomain",section:"domains"};
   case "not_verified": return {text:"reasonNotVerified",section:"domains"};
   case "expired": return {text:"reasonProofExpired",section:"domains"};
   case "expiring": return {text:check.code==="dkim_active"?"reasonDkimExpiring":"reasonProofExpiring",section:"domains"};
   case "refresh_disabled": return {text:"reasonRefreshDisabled"};
   case "disabled": return {text:check.code==="retention"?"reasonRetentionDisabled":"reasonDkimDisabled"};
   case "no_key": return check.code==="api_key"?{text:"reasonNoApiKey",section:"keys"}:{text:"reasonNoDkimKey",section:"domains"};
   case "no_sender": return {text:"reasonNoSender",section:"senders"};
   case "no_transport": return {text:"reasonNoTransport",section:"delivery"};
   case "transport_not_allowed": return {text:"reasonTransportNotAllowed",section:"delivery"};
   case "full": return {text:"reasonQueueFull"};
   case "bounce_hold": return {text:"reasonBounceHold",section:"suppressions"};
   case "delayed": return {text:"reasonQueueDelayed"};
   case "overdue": return {text:"reasonRetentionOverdue"};
   case "no_url": return {text:"reasonNoPublicUrl"};
   case "none_recent": return {text:"reasonNoTest"};
   // Waiting for an earlier step, which is reported by its own check.
   default: return null;
 }
}

function guide(readiness:api.Readiness){
 const check=(code:Code)=>readiness.checks.find(x=>x.code===code)!;
 const domain=check("domain_verified"),proof=check("dns_proof");
 const all:{id:string;name:TextKey;done:boolean;check?:api.ReadinessCheck}[]=[
   {id:"organization",name:"stepOrganization",done:true},
   {id:"domain",name:"stepDomain",done:domain.reason!=="no_domain",check:domain},
   {id:"dns",name:"stepDns",done:domain.state==="ok",check:proof.reason==="expired"?proof:domain},
   {id:"dkim",name:"stepDkim",done:check("dkim_active").state!=="blocked",check:check("dkim_active")},
   {id:"sender",name:"stepSender",done:check("sender_enabled").state==="ok",check:check("sender_enabled")},
   {id:"key",name:"stepKey",done:check("api_key").state==="ok",check:check("api_key")},
   {id:"transport",name:"stepTransport",done:check("transport").state==="ok",check:check("transport")},
   {id:"test",name:"stepTest",done:check("test_message").state==="ok",check:check("test_message")}
 ];
 const current=all.find(x=>!x.done);
 // A step not yet reached, such as a first delivery choice or the test message, is not a problem of its own.
 const problems=readiness.checks.filter(x=>x.state!=="ok"&&x.code!=="test_message"&&x.reason!=="no_transport"&&x!==current?.check&&advice(x));
 return {all,current,problems};
}

// A single-quoted shell word; an address may itself contain a quote.
const quoted=(value:string)=>"'"+value.replace(/'/g,"'\\''")+"'";
function exampleRequest(readiness:api.Readiness):string{
 const body=JSON.stringify({senderId:readiness.exampleSenderId,from:readiness.exampleFrom,recipients:["recipient@example.org"],
   subject:"Test message",textBody:"Test message"});
 return ["curl -X POST "+quoted((readiness.publicApiBaseUrl??"https://YOUR_PUBLIC_API_HOST")+"/api/email/messages"),
   "-H 'Authorization: Bearer YOUR_API_KEY'","-H 'Idempotency-Key: first-test-1'","-H 'Content-Type: application/json'",
   "-d "+quoted(body)].join(" \\\n  ");
}

/** The overview's steps and send readiness. Everything comes from the server; nothing is kept in the browser. */
export function GettingStartedPanel({language,dark,busy,onSelect,onSignedOut}:{
 language:Language;dark:boolean;busy:boolean;onSelect:(section:Section)=>void;onSignedOut:()=>void;
}){
 const t=(key:TextKey)=>translate(language,key);
 const [readiness,setReadiness]=useState<api.Readiness|null>(null);
 const [failure,setFailure]=useState<TextKey|null>(null);
 const [loading,setLoading]=useState(true);
 const latest=useRef(0);
 const signedOut=useRef(onSignedOut);
 signedOut.current=onSignedOut;
 const load=useCallback(async()=>{
   const call=++latest.current;
   setLoading(true);setFailure(null);setReadiness(null);
   try{const value=await api.readReadiness();if(call===latest.current)setReadiness(value);}
   catch(error){
     if(call!==latest.current)return;
     if(error instanceof api.ApiFailure&&error.status===401)signedOut.current();
     else setFailure(errorKey(error));
   }
   if(call===latest.current)setLoading(false);
 },[]);
 // Leaving the overview discards a late answer.
 useEffect(()=>{void load();return ()=>{latest.current++;};},[load]);

 const link=(section?:Section):Link|null=>section&&links[section]?{section,label:links[section]!}:null;
 const action=(target:Link|null)=>target&&<Button size="$3" alignSelf="flex-start" disabled={busy} onPress={()=>onSelect(target.section)}>{t(target.label)}</Button>;
 const explain=(check:api.ReadinessCheck)=>{
   const found=advice(check);
   return found&&<>
     <Paragraph>{t(found.text)}</Paragraph>
     {check.until&&<Paragraph>{t("proofEnds")}: {new Date(check.until).toLocaleString(language)}</Paragraph>}
     {action(link(found.section))}
   </>;
 };
 const state=readiness&&{ready:{title:"sendingReady",help:"readyHelp",color:dark?"#86efac":"#166534"},
   attention:{title:"sendingAttention",help:"attentionHelp",color:dark?"#fcd34d":"#92400e"},
   blocked:{title:"sendingBlocked",help:"blockedHelp",color:dark?"#fca5a5":"#991b1b"}}[readiness.state] as {title:TextKey;help:TextKey;color:string};
 const view=readiness&&guide(readiness);
 const usable=readiness&&readiness.checks.some(x=>x.code==="api_key"&&x.state==="ok")&&readiness.exampleSenderId;

 return <YStack gap="$3">
   <Paragraph fontWeight="600">{t("startTitle")}</Paragraph>
   {loading&&<Paragraph>{t("checking")}</Paragraph>}
   {failure&&<Paragraph accessibilityRole="alert">{t(failure)}</Paragraph>}
   {state&&<YStack gap="$1" testID="sending-state">
     <Paragraph fontWeight="700" color={state.color}>{t(state.title)}</Paragraph>
     <Paragraph>{t(state.help)}</Paragraph>
   </YStack>}
   {view&&view.all.map((step,index)=>{
     const current=step===view.current;
     return <YStack key={step.id} testID={"step-"+step.id} gap="$2" borderLeftWidth={3} paddingLeft="$3" borderColor={current?"$color":"$borderColor"}>
       <Paragraph fontWeight={current?"700":"400"}>{index+1}. {t(step.name)} — {t(step.done?"stepDone":current?"stepCurrent":"stepBlocked")}</Paragraph>
       {current&&step.check&&explain(step.check)}
       {!step.done&&!current&&<Paragraph size="$2">{t("stepWaiting")}</Paragraph>}
     </YStack>;
   })}
   {view&&view.problems.length>0&&<YStack gap="$3">
     <Paragraph fontWeight="600">{t("needsAction")}</Paragraph>
     {view.problems.map(check=><YStack key={check.code} testID={"check-"+check.code} gap="$2">
       <Paragraph fontWeight="600">{t(names[check.code])}</Paragraph>
       {explain(check)}
     </YStack>)}
   </YStack>}
   {usable&&readiness&&<YStack gap="$2" testID="example-request">
     <Paragraph size="$2">{t("exampleHelp")}</Paragraph>
     <CopyField block language={language} label={t("exampleRequest")} value={exampleRequest(readiness)}/>
   </YStack>}
   {!loading&&<XStack><Button size="$3" disabled={busy} onPress={()=>void load()}>{t("checkAgain")}</Button></XStack>}
 </YStack>;
}
