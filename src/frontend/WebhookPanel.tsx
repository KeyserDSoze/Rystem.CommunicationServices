import React,{useState} from "react";
import {Paragraph,YStack} from "tamagui";
import {Action,Actions,Card,Muted} from "./ui";
import {AdminField} from "./AdminField";
import {CopyField} from "./CopyField";
import {useAutoLoad,Perform} from "./useAutoLoad";
import {useTransientSecret} from "./useTransientSecret";
import * as api from "./api";
import {Language,TextKey,translate} from "./i18n";

const typeNames:Record<api.WebhookEventType,TextKey>={"email.accepted":"whTypeAccepted","email.relayed":"whTypeRelayed",
  "email.delivered":"whTypeDelivered","email.deferred":"whTypeDeferred","email.bounced":"whTypeBounced",
  "email.failed":"whTypeFailed","email.uncertain":"whTypeUncertain","email.complained":"whTypeComplained"};
const failureNames:Record<api.WebhookFailure,TextKey>={url:"whWhyUrl",dns:"whWhyDns",address:"whWhyAddress",
  connect:"whWhyConnect",tls:"whWhyTls",timeout:"whWhyTimeout",response:"whWhyResponse",status:"whWhyStatus"};
const stateNames:Record<api.WebhookDeliveryState,TextKey>={pending:"whPending",in_progress:"whSending",
  succeeded:"whSucceeded",failed:"whFailed",cancelled:"whCancelled"};
const offNames:Record<NonNullable<api.Webhook["disabledReason"]>,TextKey>={administrator:"whOffAdministrator",
  gone:"whOffGone",failing:"whOffFailing"};
const periods:[number,TextKey][]=[[24,"lastDay"],[168,"lastWeek"],[720,"lastMonth"]];
const maximumWebhooks=5;

type Note={key:TextKey;count?:number};
type Form={hook?:api.Webhook;url:string;types:api.WebhookEventType[]|null;includeRecipient:boolean};
interface Shared {language:Language;dark:boolean;busy:boolean;perform:Perform}

function words(language:Language){
  const t=(key:TextKey)=>translate(language,key);
  return {t,
    when:(value:string)=>new Date(value).toLocaleString(language),
    event:(type:api.WebhookDelivery["type"])=>type==="webhook.test"?t("whTypeTest"):`${t(typeNames[type])} (${type})`,
    answer:(failure:api.WebhookFailure|null,status:number|null)=>
      t(failure?failureNames[failure]:"whSucceeded")+(status===null?"":` (HTTP ${status})`)};
}

// "2026-12-27 09:30" in the time of the device.
function moment(text:string):Date|null{
  const parts=/^(\d{4})-(\d\d)-(\d\d)[ T](\d\d):(\d\d)$/.exec(text.trim());
  if(!parts)return null;
  const [year,month,day,hour,minute]=parts.slice(1).map(Number);
  const found=new Date(year,month-1,day,hour,minute);
  return found.getMonth()===month-1&&found.getDate()===day&&found.getHours()<24&&hour<24&&minute<60?found:null;
}

/** What was sent to one webhook, and sending past events again. */
function Deliveries({hook,language,dark,busy,perform}:{hook:api.Webhook}&Shared){
  const [page,setPage]=useState<{items:api.WebhookDelivery[];next:string|null}|null>(null);
  const [filter,setFilter]=useState<api.WebhookDeliveryState|"">("");
  const [before,setBefore]=useState<string>();
  const [from,setFrom]=useState("");
  const [to,setTo]=useState("");
  const [note,setNote]=useState<Note|null>(null);
  const {t,when,event,answer}=words(language);
  const read=async(state:api.WebhookDeliveryState|"",older?:string)=>{
    setPage(await api.listWebhookDeliveries(hook.id,state||undefined,older));
    setFilter(state);setBefore(older);
  };
  useAutoLoad(busy,perform,()=>read(""));
  const run=(work:()=>Promise<void>)=>void perform(async()=>{setNote(null);await work();},true);
  const replay=(start:Date,end:Date)=>run(async()=>{
    const count=await api.replayWebhook(hook.id,start.toISOString(),end.toISOString());
    setNote({key:"whReplayQueued",count});
    await read(filter);
  });
  const start=moment(from),end=moment(to);
  return <YStack gap="$2">
    <Actions label={t("whFilter")}>
      {([""].concat(api.webhookDeliveryStates) as (api.WebhookDeliveryState|"")[]).map(x=>
        <Action key={x||"all"} small disabled={busy} pressed={filter===x} onPress={()=>run(()=>read(x))}>
          {t(x?stateNames[x]:"whAllDeliveries")}</Action>)}
    </Actions>
    {note&&<Paragraph role="status">{t(note.key)}{note.count===undefined?"":": "+note.count}</Paragraph>}
    {page?.items.length===0&&<Paragraph>{t("whNoDeliveries")}</Paragraph>}
    {page?.items.map(x=><Card key={x.id} gap="$1">
      <Paragraph fontWeight="600">{event(x.type)} · {t(stateNames[x.state])}</Paragraph>
      <Muted>{when(x.createdAt)} · {x.eventId}</Muted>
      {x.replayed&&<Muted>{t("whReplayed")}</Muted>}
      {x.history.map(a=><Paragraph key={a.number} fontSize={14} style={{wordBreak:"break-word"}}>
        {t("whAttempt")} {a.number} · {when(a.at)} · {answer(a.failure,a.statusCode)} · {a.durationMs} ms
      </Paragraph>)}
      {x.state==="pending"&&x.nextAttemptAt&&<Muted>{t("whNextAttempt")}: {when(x.nextAttemptAt)}</Muted>}
      {hook.state==="active"&&x.type!=="webhook.test"&&x.state!=="pending"&&x.state!=="in_progress"&&
        <Action small disabled={busy} onPress={()=>run(async()=>{
          await api.redeliverWebhook(hook.id,x.id);
          setNote({key:"whQueued"});
          await read(filter,before);
        })}>{t("whSendAgain")}</Action>}
    </Card>)}
    {page?.next&&<Action disabled={busy} onPress={()=>run(()=>read(filter,page.next!))}>{t("whOlder")}</Action>}
    {hook.state==="active"&&<YStack gap="$2">
      <Paragraph fontSize={14} fontWeight="600">{t("whReplayTitle")}</Paragraph>
      <Muted>{t("whReplayHelp")}</Muted>
      <Actions>{periods.map(([hours,label])=><Action key={hours} small disabled={busy} onPress={()=>{
        const now=new Date();
        replay(new Date(now.getTime()-hours*3600_000),now);
      }}>{t(label)}</Action>)}</Actions>
      <AdminField label={t("whFrom")} value={from} onChange={setFrom} dark={dark} busy={busy} maxLength={16}/>
      <AdminField label={t("whTo")} value={to} onChange={setTo} dark={dark} busy={busy} maxLength={16}/>
      <Action disabled={busy||!start||!end||start>=end} onPress={()=>replay(start!,end!)}>{t("whSendPeriod")}</Action>
    </YStack>}
  </YStack>;
}

export function WebhookPanel({language,dark,busy,perform}:Shared){
  const [hooks,setHooks]=useState<api.Webhook[]|null>(null);
  const [form,setForm]=useState<Form|null>(null);
  const [confirm,setConfirm]=useState<{id:string;action:"rotate"|"off"|"delete"}|null>(null);
  const [overlap,setOverlap]=useState("24");
  const [open,setOpen]=useState<string|null>(null);
  const [note,setNote]=useState<Note|null>(null);
  const [secret,disclose,forget]=useTransientSecret<string>();
  const {t,when,event,answer}=words(language);
  const reload=async()=>{setConfirm(null);setHooks(await api.listWebhooks());};
  useAutoLoad(busy,perform,reload);
  const run=(work:()=>Promise<void>)=>void perform(async()=>{setNote(null);await work();},true);
  const change=(work:()=>Promise<void>,said?:TextKey)=>run(async()=>{
    await work();
    if(said)setNote({key:said});
    await reload();
  });
  const save=(edited:Form)=>change(async()=>{
    const settings={url:edited.url.trim(),types:edited.types,includeRecipient:edited.includeRecipient};
    if(edited.hook){await api.updateWebhook(edited.hook,settings);setForm(null);return;}
    const made=await api.createWebhook(settings);
    setForm(null);disclose(made);
  });
  // No type chosen means all of them.
  const toggle=(edited:Form,type:api.WebhookEventType)=>{
    const chosen=api.webhookEventTypes.filter(x=>(x===type)!==(edited.types?.includes(x)??false));
    setForm({...edited,types:chosen.length?chosen:null});
  };
  const choice=(name:string,chosen:boolean,onPress:()=>void)=>
    <Action key={name} label={name} small disabled={busy} pressed={chosen} onPress={onPress}>{name}{chosen?" ✓":""}</Action>;

  if(secret)return <Card>
    <Paragraph accessibilityRole="alert">{t("whSecretWarning")}</Paragraph>
    <CopyField language={language} label={t("whSecret")} value={secret}/>
    <Action kind="primary" onPress={forget}>{t("dismissSecret")}</Action>
  </Card>;

  const editor=form&&<Card>
    <AdminField label={t("whUrl")} value={form.url} onChange={url=>setForm({...form,url})} dark={dark} busy={busy} maxLength={2048} keyboardType="url"/>
    <Muted>{t("whUrlHelp")}</Muted>
    {form.hook&&form.url.trim()!==form.hook.url&&<Muted>{t("whUrlChange")}</Muted>}
    <Paragraph fontSize={14} fontWeight="600">{t("whEvents")}</Paragraph>
    <Actions label={t("whEvents")}>
      {choice(t("whAllEvents"),form.types===null,()=>setForm({...form,types:null}))}
      {api.webhookEventTypes.map(x=>choice(event(x),form.types?.includes(x)??false,()=>toggle(form,x)))}
    </Actions>
    <Actions>{choice(t("whIncludeRecipient"),form.includeRecipient,()=>setForm({...form,includeRecipient:!form.includeRecipient}))}</Actions>
    <Muted>{t("whRecipientHelp")}</Muted>
    <Actions>
      <Action kind="primary" disabled={busy||!form.url.trim()} onPress={()=>save(form)}>{t(form.hook?"whSave":"whAdd")}</Action>
      <Action kind="quiet" disabled={busy} onPress={()=>setForm(null)}>{t("cancel")}</Action>
    </Actions>
  </Card>;

  return <YStack gap="$3">
    <Muted>{t("whIntro")}</Muted>
    <Actions>
      <Action disabled={busy} onPress={()=>run(reload)}>{t("whRefresh")}</Action>
      <Action kind="primary" disabled={busy||!!form||(hooks?.length??0)>=maximumWebhooks}
        onPress={()=>{setConfirm(null);setForm({url:"",types:null,includeRecipient:false});}}>{t("whNew")}</Action>
    </Actions>
    {(hooks?.length??0)>=maximumWebhooks&&<Muted>{t("whLimit")}</Muted>}
    {note&&<Paragraph role="status">{t(note.key)}</Paragraph>}
    {form&&!form.hook&&editor}
    {hooks?.length===0&&<Paragraph>{t("whNone")}</Paragraph>}
    {hooks?.map(x=>form?.hook?.id===x.id?<React.Fragment key={x.id}>{editor}</React.Fragment>:<Card key={x.id} gap="$2">
      <Paragraph fontSize={17} fontWeight="700" style={{wordBreak:"break-all"}}>{x.url}</Paragraph>
      <Paragraph fontWeight="600">{t(x.state==="active"?"whStateActive":x.state==="pending"?"whStatePending":offNames[x.disabledReason??"administrator"])}</Paragraph>
      {x.testing&&<Muted>{t("whTesting")}</Muted>}
      <Muted>{t("whSubscribed")}: {x.types?x.types.map(event).join(", "):t("whAllEvents")}</Muted>
      <Muted>{t(x.includeRecipient?"whRecipientOn":"whRecipientOff")}</Muted>
      {x.lastSuccessAt&&<Muted>{t("whLastSuccess")}: {when(x.lastSuccessAt)}</Muted>}
      {x.lastFailureAt&&<Muted>{t("whLastFailure")}: {when(x.lastFailureAt)} — {answer(x.lastFailure,x.lastStatus)}</Muted>}
      {x.waiting>0&&<Muted>{t("whWaiting")}: {x.waiting}</Muted>}
      {x.previousSecretExpiresAt&&<Muted>{t("whOldSecret")} {when(x.previousSecretExpiresAt)}</Muted>}
      {confirm?.id!==x.id?<Actions>
        {x.state!=="disabled"&&<Action disabled={busy} onPress={()=>change(()=>api.testWebhook(x.id),"whTestSent")}>{t("whTest")}</Action>}
        <Action disabled={busy||!!form} onPress={()=>{setConfirm(null);setForm({hook:x,url:x.url,types:x.types,includeRecipient:x.includeRecipient});}}>{t("whEdit")}</Action>
        <Action disabled={busy} onPress={()=>{setOverlap("24");setConfirm({id:x.id,action:"rotate"});}}>{t("whRotate")}</Action>
        {x.state==="disabled"
          ?<Action disabled={busy} onPress={()=>change(()=>api.setWebhookEnabled(x,true),"whTurnedOn")}>{t("whTurnOn")}</Action>
          :<Action disabled={busy} onPress={()=>setConfirm({id:x.id,action:"off"})}>{t("whTurnOff")}</Action>}
        <Action disabled={busy} expanded={open===x.id} onPress={()=>setOpen(open===x.id?null:x.id)}>{t(open===x.id?"whCloseDeliveries":"whDeliveries")}</Action>
        <Action kind="danger" disabled={busy} onPress={()=>setConfirm({id:x.id,action:"delete"})}>{t("whDelete")}</Action>
      </Actions>:<YStack gap="$2">
        {confirm.action==="rotate"&&<>
          <AdminField label={t("whOverlap")} value={overlap} onChange={setOverlap} dark={dark} busy={busy} maxLength={3} keyboardType="number-pad"/>
          <Paragraph>{t("whRotateWarning")}</Paragraph>
        </>}
        {confirm.action!=="rotate"&&<Paragraph>{t(confirm.action==="off"?"whTurnOffWarning":"whDeleteWarning")}</Paragraph>}
        <Actions>
          {confirm.action==="rotate"?<Action kind="primary" disabled={busy||!/^\d+$/.test(overlap)||Number(overlap)>168}
              onPress={()=>change(async()=>disclose(await api.rotateWebhookSecret(x,Number(overlap))))}>{t("whConfirmRotate")}</Action>:
            confirm.action==="off"?<Action kind="danger" disabled={busy} onPress={()=>change(()=>api.setWebhookEnabled(x,false))}>{t("whConfirmTurnOff")}</Action>:
            <Action kind="danger" disabled={busy} onPress={()=>change(async()=>{await api.deleteWebhook(x);setOpen(null);})}>{t("whConfirmDelete")}</Action>}
          <Action kind="quiet" disabled={busy} onPress={()=>setConfirm(null)}>{t("cancel")}</Action>
        </Actions>
      </YStack>}
      {open===x.id&&<Deliveries key={x.state} hook={x} language={language} dark={dark} busy={busy} perform={perform}/>}
    </Card>)}
  </YStack>;
}
