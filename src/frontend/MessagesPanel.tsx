import React,{useEffect,useRef,useState} from "react";
import {Paragraph,XStack,YStack} from "tamagui";
import {Action,Actions,Card,Muted,Subtitle,useColors} from "./ui";
import {AdminField} from "./AdminField";
import {useAutoLoad,Perform} from "./useAutoLoad";
import * as api from "./api";
import {Language,TextKey,translate} from "./i18n";
import {errorKey} from "./errors";
import {Section} from "./PortalNavigation";
import {ServiceLabel,useServices} from "./services";

type Link={section:Section;label:TextKey};
type Period=""|"day"|"week"|"month";
interface Filters {state:api.MessageState|"";sender:string;period:Period;from:string}
const noFilters:Filters={state:"",sender:"",period:"",from:""};
const periodHours:Record<Period,number>={"":0,day:24,week:168,month:720};
// The API takes UTC instants to the second.
const since=(period:Period)=>period?new Date(Date.now()-periodHours[period]*3600_000).toISOString().slice(0,19)+"Z":"";

const stateFilters:[api.MessageState|"",TextKey][]=[["","allStates"],["pending","filterWaiting"],["sending","filterSending"],
  ["accepted_by_transport","filterAccepted"],["failed","filterFailed"],["uncertain","filterUncertain"]];
const periodFilters:[Period,TextKey][]=[["","anyTime"],["day","lastDay"],["week","lastWeek"],["month","lastMonth"]];
const recipientNames:Record<api.RecipientState,TextKey>={pending:"rcptPending",deferred:"rcptDeferred",accepted:"rcptAccepted",
  rejected:"rcptRejected",expired:"rcptExpired",failed:"rcptFailed",uncertain:"rcptUncertain"};
const transportNames:Record<api.TransportKind,TextKey>={platform_relay:"transportPlatform",tenant_relay:"transportTenant",direct:"transportDirect"};

const reasons:Record<string,TextKey>={authorization_denied:"whyAuthorizationDenied",recipient_suppressed:"whyRecipientSuppressed",
  expired:"whyExpired",permanent_failure:"whyPermanentFailure",transport_not_allowed:"whyTransportNotAllowed",
  not_configured:"whyNotConfigured",credential_unavailable:"whyCredentialUnavailable",signing_unavailable:"whySigningUnavailable",
  not_started:"whyNotStarted",connection_lost:"whyConnectionLost",relay_reply:"whyRelayReply",invalid_message:"whyInvalidMessage",
  dns_failed:"whyDnsFailed",address_not_allowed:"whyAddressNotAllowed",tls_failed:"whyTlsFailed",auth_failed:"whyAuthFailed",
  connect_failed:"whyConnectFailed",timeout:"whyTimeout",dsn_unsupported:"whyDsnUnsupported",
  // Messages sent from mail programs, which are kept in the content store until they leave.
  content_unavailable:"whyContentUnavailable",content_unreadable:"whyContentUnreadable",encoding_unsupported:"whyEncodingUnsupported",
  // Attachments.
  attachment_rejected:"whyAttachmentRejected",scanner_unavailable:"whyScannerUnavailable",message_too_large:"whyRelayTooLarge"};
// Problems with the relay itself: whoever owns that relay can repair them.
const relayReasons=["credential_unavailable","connection_lost","relay_reply","dns_failed","address_not_allowed","tls_failed",
  "auth_failed","connect_failed","timeout","dsn_unsupported","message_too_large"];
// The same words mean something else when there is no relay between the platform and the recipient.
const directReasons:Record<string,TextKey>={direct_disabled:"whyDirectDisabled",direct_paused:"whyDirectPaused",
  no_sending_address:"whyNoSendingAddress",sender_domain_not_ready:"whySenderDomainNotReady",rate_limited:"whyRateLimited",
  warmup_limit:"whyWarmup",destination_cooldown:"whyCooldown",null_mx:"whyNullMx",no_such_domain:"whyNoSuchDomain",
  no_public_address:"whyNoPublicAddress",dns_failed:"whyDirectDns",address_family:"whyAddressFamily",message_too_large:"whyTooLarge",
  reply_too_large:"whyReplyTooLarge",tls_failed:"whyDirectTls",connect_failed:"whyDirectConnect",timeout:"whyDirectTimeout",
  connection_lost:"whyDirectLost"};
// What the platform operator can repair for direct delivery.
const operatorReasons=["direct_disabled","direct_paused","no_sending_address"];
const encryptionNames:Record<api.Encryption,TextKey>={verified:"tlsVerified",unverified:"tlsUnverified",none:"tlsNone"};
const domains:Link={section:"domains",label:"openDomains"},suppressions:Link={section:"suppressions",label:"openSuppressions"},
  delivery:Link={section:"delivery",label:"openDelivery"},guide:Link={section:"overview",label:"openGuide"};

/** What happened, in the words of 002-FR-015. An accepted message is never called delivered. */
function outcome(message:api.Message):{title:TextKey;help?:TextKey;tone:"good"|"warn"|"bad"|"muted"}{
  const tried=message.deliveries.some(x=>x.attempts>0);
  switch(message.state){
    case "pending": return tried?{title:"msgRetrying",help:"msgRetryingHelp",tone:"warn"}:{title:"msgWaiting",help:"msgWaitingHelp",tone:"muted"};
    case "sending": return {title:"msgSending",tone:"muted"};
    // Accepted first and returned later: for everyone, that is what happened to it.
    case "accepted_by_transport": return message.recipients.length>0&&message.recipients.every(x=>x.bounce==="bounced")
      ?{title:"msgReturned",help:"msgReturnedHelp",tone:"bad"}:message.recipients.some(x=>x.state!=="accepted"||x.bounce==="bounced")
      ?{title:"msgAcceptedPartly",help:"msgAcceptedHelp",tone:"warn"}:{title:"msgAccepted",help:"msgAcceptedHelp",tone:"good"};
    case "failed": return {title:"msgFailed",help:"msgFailedHelp",tone:"bad"};
    case "uncertain": return {title:"msgUncertain",help:"msgUncertainHelp",tone:"warn"};
  }
}
// A message delivered directly was handed to the recipient's own server.
const directly=(message:api.Message)=>message.deliveries.length>0&&message.deliveries.every(x=>x.transport==="direct");
const finished=(message:api.Message)=>message.state!=="pending"&&message.state!=="sending";

/** Why the last attempt did not end in acceptance, and where that can be solved. */
function problem(message:api.Message,platform:boolean):{text:TextKey;code?:string;links:Link[];ask?:TextKey}|null{
  if(message.state==="uncertain")return null;
  const unit=message.deliveries.find(x=>x.reason);
  const reason=unit?.reason??message.failure;
  if(!reason||message.state==="accepted_by_transport"&&!relayReasons.includes(reason))return null;
  const direct=unit?.transport==="direct";
  const text=(direct?directReasons[reason]:undefined)??reasons[reason];
  if(!text)return {text:"whyOther",code:reason,links:[guide]};
  if(reason==="authorization_denied")return {text:message.origin==="mailbox"?"whyMailboxDenied":text,links:[{section:"senders",label:"openSenders"},guide]};
  if(reason==="recipient_suppressed")return {text,links:[suppressions]};
  if(reason==="signing_unavailable")return {text,links:[domains,guide]};
  if(reason==="not_configured"||reason==="transport_not_allowed")return {text,links:[delivery]};
  if(direct){
    if(reason==="sender_domain_not_ready")return {text,links:[domains,delivery]};
    if(!operatorReasons.includes(reason))return {text,links:[]};
    return platform?{text,links:[{section:"deliveryPlatform",label:"openDeliveryPlatform"}]}:{text,links:[],ask:"askPlatformDirect"};
  }
  if(relayReasons.includes(reason)){
    if(unit?.transport!=="platform_relay")return {text,links:[delivery]};
    return platform?{text,links:[{section:"deliveryPlatform",label:"openDeliveryPlatform"}]}:{text,links:[],ask:"askPlatformRelay"};
  }
  return {text,links:[guide]};
}

interface Words {t:(key:TextKey)=>string;when:(value:string)=>string;busy:boolean;platform:boolean;onSelect:(section:Section)=>void}

function Links({links,busy,t,onSelect}:{links:Link[]}&Pick<Words,"busy"|"t"|"onSelect">){
  return links.length===0?null:<Actions>{links.map(x=><Action key={x.section} disabled={busy} onPress={()=>onSelect(x.section)}>{t(x.label)}</Action>)}</Actions>;
}
export function Headline({message,t}:{message:api.Message;t:Words["t"]}){
  const c=useColors(),found=outcome(message);
  const title:TextKey=!directly(message)?found.title:found.title==="msgAccepted"?"msgAcceptedDirect":
    found.title==="msgAcceptedPartly"?"msgAcceptedDirectPartly":found.title;
  return <Paragraph fontSize={16} fontWeight="700" color={(found.tone==="muted"?c.text:c[found.tone]) as never}>{t(title)}</Paragraph>;
}
function Recipients({message,t}:{message:api.Message;t:Words["t"]}){
  return <YStack>{message.recipients.map((x,index)=><Paragraph key={index} fontSize={14} style={{wordBreak:"break-word"}}>
    {x.kind==="to"?"":x.kind==="cc"?"Cc ":"Bcc "}{x.address??t("addressGone")} — {t(x.state==="accepted"&&directly(message)?"rcptAcceptedDirect":recipientNames[x.state])}
    {x.bounce?" · "+t(x.bounce==="bounced"?"bounceHard":"bounceDelayed"):""}
  </Paragraph>)}</YStack>;
}
const eventNames:Record<api.MessageEvent["type"],TextKey>={"email.accepted":"evAccepted","email.relayed":"rcptAccepted",
  "email.delivered":"rcptAcceptedDirect","email.deferred":"evDeferred","email.bounced":"evBounced","email.failed":"evFailed",
  "email.uncertain":"evUncertain","email.complained":"evComplained"};
const eventReasonNames:Record<NonNullable<api.MessageEvent["reason"]>,TextKey>={mailbox_unknown:"evrMailbox",rejected:"evrRejected",
  domain_invalid:"evrDomain",null_mx:"evrNullMx",message_too_large:"evrTooLarge",temporary:"evrTemporary",throttled:"evrThrottled",
  dns_unavailable:"evrDns",connection_failed:"evrConnection",tls_policy:"evrTls",expired:"evrExpired",
  authorization_denied:"evrAuthorization",recipient_suppressed:"evrSuppressed",transport_unavailable:"evrTransport",
  handoff_unknown:"evrHandoff",complaint:"evrComplaint",attachment_rejected:"evrAttachment"};
/** What happened to the message and to each recipient, oldest first. */
function Timeline({message,words}:{message:api.Message;words:Words}){
  const {t,when}=words;
  const who=(index:number)=>{
    const found=message.recipients[index];
    return (!found||found.kind==="to"?"":found.kind==="cc"?"Cc ":"Bcc ")+(found?.address??t("addressGone"));
  };
  return message.events.length===0?null:<YStack testID="timeline" gap="$1">
    <Paragraph fontSize={14} fontWeight="600">{t("timelineTitle")}</Paragraph>
    <YStack role="list">{message.events.map(x=><Paragraph key={x.sequence} role="listitem" fontSize={14} style={{wordBreak:"break-word"}}>
      {when(x.occurredAt)} · {t(eventNames[x.type])}
      {x.recipientIndex===null?"":" — "+who(x.recipientIndex)}
      {x.reason?": "+t(eventReasonNames[x.reason]):""}
      {x.smtpCode===null?"":" ("+x.smtpCode+(x.enhancedStatus?" "+x.enhancedStatus:"")+")"}
    </Paragraph>)}</YStack>
    <Muted>{t("timelineKept")}</Muted>
  </YStack>;
}

/** The explanation and the facts of one message: attempts, replies, next retry and delivery option. */
function Facts({message,words}:{message:api.Message;words:Words}){
  const {t,when,busy,platform,onSelect}=words;
  const help=outcome(message).help,why=problem(message,platform);
  const replies=message.recipients.filter(x=>x.replyCode!==null);
  return <YStack gap="$2">
    {help&&<Paragraph fontSize={14} lineHeight={21}>{t(help)}</Paragraph>}
    {why&&<YStack gap="$2">
      <Paragraph fontSize={14} fontWeight="600">{t(why.text)}{why.code?" "+why.code:""}</Paragraph>
      {why.ask&&<Paragraph fontSize={14}>{t(why.ask)}</Paragraph>}
      <Links links={why.links} busy={busy} t={t} onSelect={onSelect}/>
    </YStack>}
    {replies.map((x,index)=><Muted key={index}>{t("serverReply")} {x.replyCode} {x.enhancedStatus??""}{replies.length>1?" — "+(x.address??t("addressGone")):""}</Muted>)}
    {message.deliveries.map((x,index)=><YStack key={index}>
      <Muted>{t("deliveryVia")} {t(transportNames[x.transport])} · {t("attemptsLabel")} {x.attempts}</Muted>
      {x.tls&&<Muted>{t("encryption")} {t(encryptionNames[x.tls])}</Muted>}
      {x.state==="pending"&&x.attempts>0&&x.nextAttemptAt&&<Muted>{t("nextAttemptAt")} {when(x.nextAttemptAt)}. {t("retriesStop")} {when(x.expiresAt)}.</Muted>}
    </YStack>)}
    <Muted>{t("createdLabel")} {when(message.createdAt)}</Muted>
    <Timeline message={message} words={words}/>
  </YStack>;
}

const FOLLOW_FAST_MS=2000,FOLLOW_SLOW_MS=10_000,FOLLOW_FAST_FOR_MS=30_000,FOLLOW_FOR_MS=300_000;
/** Reads one message until it is finished: every 2 seconds at first, then every 10, and at most for 5 minutes. */
export function useFollow(id:string,round:number,onRead:(message:api.Message)=>void,onSignedOut:()=>void){
  const [stopped,setStopped]=useState<TextKey|null>(null);
  const callbacks=useRef({onRead,onSignedOut});
  callbacks.current={onRead,onSignedOut};
  useEffect(()=>{
    if(!id)return;
    let alive=true,timer:ReturnType<typeof setTimeout>;
    const started=Date.now();
    setStopped(null);
    const next=(delay:number)=>{timer=setTimeout(()=>void read(),delay);};
    const read=async()=>{
      try{
        const message=await api.readMessage(id);
        if(!alive)return;
        callbacks.current.onRead(message);
        if(finished(message))return;
        const age=Date.now()-started;
        if(age>=FOLLOW_FOR_MS)setStopped("followStopped");
        else next(age<FOLLOW_FAST_FOR_MS?FOLLOW_FAST_MS:FOLLOW_SLOW_MS);
      }catch(failure){
        if(!alive)return;
        const status=failure instanceof api.ApiFailure?failure.status:0;
        if(status===401)callbacks.current.onSignedOut();
        else if(status===429&&Date.now()-started<FOLLOW_FOR_MS)next(FOLLOW_SLOW_MS);
        else setStopped("followFailed");
      }
    };
    next(0);
    return ()=>{alive=false;clearTimeout(timer);};
  },[id,round]);
  return stopped;
}

type Refusal={text:TextKey;minutes?:number;links:Link[]};
function refusalOf(failure:unknown):Refusal|null{
  if(!(failure instanceof api.ApiFailure))return null;
  switch(failure.code){
    case "recipient_invalid": case "content_rejected": case "content_check_unavailable": return {text:errorKey(failure),links:[]};
    case "recipient_suppressed": case "sending_on_hold": return {text:errorKey(failure),links:[suppressions]};
    case "sender_not_ready": return {text:errorKey(failure),links:[domains,guide]};
    case "sender_domain_not_ready": return {text:errorKey(failure),links:[domains,delivery]};
    case "transport_not_configured": return {text:errorKey(failure),links:[delivery]};
    case "subscription_inactive": return {text:errorKey(failure),links:[{section:"subscription",label:"openSubscription"}]};
    case "test_limit_reached": return failure.retryAfter
      ?{text:"testLimit",minutes:Math.ceil(failure.retryAfter/60),links:[]}:{text:errorKey(failure),links:[]};
    default: return null;
  }
}

/** Send a test, follow it, and see the messages of the organization. Nothing is kept in the browser. */
export function MessagesPanel({language,dark,busy,perform,platform,onSelect,onSignedOut}:{
  language:Language;dark:boolean;busy:boolean;perform:Perform;platform:boolean;
  onSelect:(section:Section)=>void;onSignedOut:()=>void;
}){
  const t=(key:TextKey)=>translate(language,key);
  const words:Words={t,busy,platform,onSelect,when:value=>new Date(value).toLocaleString(language)};
  const services=useServices(language);
  const [senders,setSenders]=useState<api.Sender[]>([]);
  const [loaded,setLoaded]=useState(false);
  const [sender,setSender]=useState("");
  const [recipient,setRecipient]=useState("");
  const [refusal,setRefusal]=useState<Refusal|null>(null);
  const [follow,setFollow]=useState({id:"",round:0});
  const [followed,setFollowed]=useState<api.Message|null>(null);
  const [filters,setFilters]=useState<Filters>(noFilters);
  const [after,setAfter]=useState("");
  const [page,setPage]=useState<api.MessagePage>({items:[],next:null});
  const [opened,setOpened]=useState("");
  const latest=useRef(0);
  const view=useRef({filters,after,opened});
  view.current={filters,after,opened};

  // A late answer of an earlier choice is dropped.
  const list=async(chosen:Filters,cursor:string)=>{
    const call=++latest.current;
    const answer=await api.listMessages({state:chosen.state,sender:chosen.sender,from:chosen.from,after:cursor,serviceId:services.filter});
    if(call!==latest.current)return;
    // The list has no events: an open message is read again so that its timeline stays.
    const shown=answer.items.some(x=>x.id===view.current.opened)?await api.readMessage(view.current.opened):null;
    if(call!==latest.current)return;
    setFilters(chosen);setAfter(cursor);setPage(shown?{...answer,items:answer.items.map(x=>x.id===shown.id?shown:x)}:answer);
    return answer;
  };
  const reload=async()=>{
    const found=await api.listSenders(undefined,services.filter);
    setSenders(found);
    const usable=found.filter(x=>x.enabled);
    setSender(old=>usable.some(x=>x.id===old)?old:usable.length===1?usable[0].id:"");
    const answer=await list(view.current.filters,view.current.after);
    // A test still on its way is followed again, for instance after repairing the relay on another screen.
    const unfinished=answer?.items.find(x=>x.origin==="portal_test"&&!finished(x));
    if(unfinished)setFollow(old=>old.id?old:{id:unfinished.id,round:0});
    setLoaded(true);
  };
  useAutoLoad(busy,perform,reload);
  const stopped=useFollow(follow.id,follow.round,message=>{
    setFollowed(message);
    setPage(old=>({...old,items:old.items.map(x=>x.id===message.id?message:x)}));
  },onSignedOut);

  const choose=(change:Partial<Filters>)=>{
    const next={...filters,...change};
    if(change.period!==undefined)next.from=since(change.period);
    void perform(async()=>{await list(next,"");},true);
  };
  const send=()=>void perform(async()=>{
    setRefusal(null);
    let id:string;
    try{id=await api.sendTestMessage(sender,recipient.trim());}
    catch(failure){
      const found=refusalOf(failure);
      if(!found)throw failure;
      setRefusal(found);return;
    }
    setFollowed(null);setFollow({id,round:0});
    await list(view.current.filters,view.current.after);
  },true);

  const usable=senders.filter(x=>x.enabled);
  return <YStack gap="$3">
    <Action disabled={busy} onPress={()=>void perform(reload,true)}>{t("loadMessages")}</Action>
    {loaded&&<>
      <Card testID="test-form">
        <Subtitle>{t("testTitle")}</Subtitle>
        <Muted>{t("testIntro")}</Muted>
        {usable.length===0?<>
          <Paragraph>{t("testNoSender")}</Paragraph>
          <Links links={[{section:"senders",label:"openSenders"}]} busy={busy} t={t} onSelect={onSelect}/>
        </>:<>
          <Paragraph fontSize={14} fontWeight="600">{t("testFrom")}</Paragraph>
          <Actions>{usable.map(x=><Action key={x.id} disabled={busy} pressed={sender===x.id} onPress={()=>setSender(x.id)}>{x.address}</Action>)}</Actions>
          <AdminField label={t("testTo")} value={recipient} onChange={setRecipient} dark={dark} busy={busy} maxLength={254} keyboardType="email-address"/>
          <Action kind="primary" disabled={busy||!sender||!recipient.trim()} onPress={send}>{t("testSend")}</Action>
        </>}
        {refusal&&<YStack gap="$2" testID="test-refusal">
          <Paragraph accessibilityRole="alert" fontWeight="600">{t(refusal.text).replace("%m",String(refusal.minutes??""))}</Paragraph>
          <Links links={refusal.links} busy={busy} t={t} onSelect={onSelect}/>
        </YStack>}
      </Card>
      {follow.id&&<Card testID="test-status" aria-live="polite">
        <Subtitle>{t("testStatus")}</Subtitle>
        {!followed&&!stopped&&<Paragraph>{t("followChecking")}</Paragraph>}
        {followed&&<>
          <Headline message={followed} t={t}/>
          <Recipients message={followed} t={t}/>
          <Facts message={followed} words={words}/>
          {followed.state==="pending"&&followed.deliveries.every(x=>x.attempts===0)&&(stopped||Date.now()-Date.parse(followed.createdAt)>60_000)&&<>
            <Paragraph fontSize={14}>{t("msgNeverTried")}</Paragraph>
            <Links links={[guide]} busy={busy} t={t} onSelect={onSelect}/>
          </>}
          {followed.state==="accepted_by_transport"&&<>
            <Muted>{t("testGuideDone")}</Muted>
            <Links links={[guide]} busy={busy} t={t} onSelect={onSelect}/>
          </>}
          {!finished(followed)&&!stopped&&<Muted>{t("followChecking")}</Muted>}
        </>}
        {stopped&&<>
          <Paragraph>{t(stopped)}</Paragraph>
          <Action disabled={busy} onPress={()=>setFollow(x=>({id:x.id,round:x.round+1}))}>{t("checkAgain")}</Action>
        </>}
      </Card>}

      <Subtitle>{t("listTitle")}</Subtitle>
      <Muted>{t("listHelp")}</Muted>
      <Card testID="message-filters" gap="$2">
        <Paragraph fontSize={14} fontWeight="600">{t("filterState")}</Paragraph>
        <Actions>{stateFilters.map(([value,label])=><Action key={value} small disabled={busy} pressed={filters.state===value} onPress={()=>choose({state:value})}>{t(label)}</Action>)}</Actions>
        <Paragraph fontSize={14} fontWeight="600">{t("filterTime")}</Paragraph>
        <Actions>{periodFilters.map(([value,label])=><Action key={value} small disabled={busy} pressed={filters.period===value} onPress={()=>choose({period:value})}>{t(label)}</Action>)}</Actions>
        {senders.length>0&&<>
          <Paragraph fontSize={14} fontWeight="600">{t("filterSender")}</Paragraph>
          <Actions>
            <Action small disabled={busy} pressed={filters.sender===""} onPress={()=>choose({sender:""})}>{t("allSenders")}</Action>
            {senders.map(x=><Action key={x.id} small disabled={busy} pressed={filters.sender===x.id} onPress={()=>choose({sender:x.id})}>{x.address}</Action>)}
          </Actions>
        </>}
      </Card>
      {page.items.length===0&&<Paragraph>{t("noMessages")}</Paragraph>}
      {page.items.map(x=><Card key={x.id} testID={"message-"+x.id} gap="$2">
        <XStack flexWrap="wrap" alignItems="center" justifyContent="space-between" gap="$2">
          <Paragraph fontWeight="700" flexShrink={1} style={{wordBreak:"break-word"}}>{x.subject??t(x.origin==="mailbox"?"subjectPrivate":"subjectGone")}</Paragraph>
          <Muted>{t(x.origin==="portal_test"?"originTest":x.origin==="mailbox"?"originMailbox":"originApi")} · {words.when(x.createdAt)}</Muted>
        </XStack>
        <Headline message={x} t={t}/>
        <Muted>{t("fromLabel")} {x.from}</Muted>
        <ServiceLabel language={language} id={x.serviceId}/>
        <Recipients message={x} t={t}/>
        {opened===x.id&&<Facts message={x} words={words}/>}
        <Action small expanded={opened===x.id} disabled={busy} onPress={()=>{
          if(opened===x.id){setOpened("");return;}
          setOpened(x.id);
          void perform(async()=>{const fresh=await api.readMessage(x.id);
            setPage(old=>({...old,items:old.items.map(y=>y.id===fresh.id?fresh:y)}));},true);
        }}>{t(opened===x.id?"hideDetails":"details")}</Action>
      </Card>)}
      <Actions>
        {after&&<Action disabled={busy} onPress={()=>void perform(async()=>{await list(filters,"");},true)}>{t("firstPage")}</Action>}
        {page.next&&<Action disabled={busy} onPress={()=>void perform(async()=>{await list(filters,page.next!);},true)}>{t("nextPage")}</Action>}
      </Actions>
    </>}
  </YStack>;
}
