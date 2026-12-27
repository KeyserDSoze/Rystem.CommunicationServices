import React,{useRef,useState} from "react";
import {Paragraph,XStack,YStack} from "tamagui";
import {Action,Actions,Card,Muted,Subtitle} from "./ui";
import {AdminField} from "./AdminField";
import {CopyField} from "./CopyField";
import {useAutoLoad,Perform} from "./useAutoLoad";
import * as api from "./api";
import {Language,TextKey,translate} from "./i18n";
import {Section} from "./PortalNavigation";
import {ServiceLabel,useNewService,useServices} from "./services";
import {quoted} from "./GettingStartedPanel";
import {Edits,TemplateEditor} from "./TemplateEditor";
import {fieldsOf,fill} from "./templateContent";

interface Opened {
  detail:api.TemplateDetail;
  /** The version on screen, and the one applications receive. */
  version:api.TemplateVersion|null;current:api.TemplateVersion|null;
}
interface Around {senders:api.Sender[];keys:api.KeyMetadata[];readiness:api.Readiness|null}
type T=(key:TextKey)=>string;
const states:Record<api.VersionState,TextKey>={draft:"tplStateDraft",published:"tplStatePublished",retired:"tplStateRetired"};
const usableSenders=(detail:api.TemplateDetail,senders:api.Sender[])=>
  senders.filter(x=>x.enabled&&(detail.usage.allSenders||detail.usage.senderIds.includes(x.id)));

async function read(detail:api.TemplateDetail,number?:number):Promise<Opened>{
  const chosen=number??detail.draftVersion??detail.currentVersion??detail.versions.at(-1)?.number;
  const version=chosen?await api.readTemplateVersion(detail.id,chosen):null;
  const current=detail.currentVersion===null?null
    :detail.currentVersion===chosen?version:await api.readTemplateVersion(detail.id,detail.currentVersion);
  return {detail,version,current};
}

/** The request an application makes to send the version in use. */
function command(detail:api.TemplateDetail,current:api.TemplateVersion,around:Around):string{
  const allowed=usableSenders(detail,around.senders);
  const sender=allowed.find(x=>x.id===around.readiness?.exampleSenderId)??allowed[0];
  const fields=fieldsOf(current);
  const body=JSON.stringify({senderId:sender?.id??"YOUR_SENDER_ID",from:sender?.address??"sender@your-domain",
    recipients:["recipient@example.org"],templateId:detail.id,...(fields.length?{variables:fill(fields,current.sampleVariables)}:{})});
  return ["curl -X POST "+quoted((around.readiness?.publicApiBaseUrl??"https://YOUR_PUBLIC_API_HOST")+"/api/email/messages"),
    "-H 'Authorization: Bearer YOUR_API_KEY'","-H 'Idempotency-Key: first-templated-1'","-H 'Content-Type: application/json'",
    "-d "+quoted(body)].join(" \\\n  ");
}

/** Which senders and API keys may send this template. */
function Usage({detail,senders,keys,t,busy,onSave}:{
  detail:api.TemplateDetail;senders:api.Sender[];keys:api.KeyMetadata[];t:T;busy:boolean;onSave:(usage:api.TemplateUsage)=>void;
}){
  const [usage,setUsage]=useState(detail.usage);
  const toggle=(list:string[],id:string)=>list.includes(id)?list.filter(x=>x!==id):[...list,id];
  const offered=keys.filter(x=>x.revokedAt===null||usage.keyIds.includes(x.id));
  return <Card testID="template-usage">
    <Subtitle>{t("tplUsageTitle")}</Subtitle>
    <Muted>{t("tplUsageHelp")}</Muted>
    <Actions>
      <Action small disabled={busy} pressed={usage.allSenders} onPress={()=>setUsage({...usage,allSenders:true,senderIds:[]})}>{t("allSenders")}</Action>
      <Action small disabled={busy} pressed={!usage.allSenders} onPress={()=>setUsage({...usage,allSenders:false})}>{t("tplSelectedSenders")}</Action>
    </Actions>
    {!usage.allSenders&&<Actions>{senders.map(x=><Action key={x.id} small disabled={busy} pressed={usage.senderIds.includes(x.id)}
      onPress={()=>setUsage({...usage,senderIds:toggle(usage.senderIds,x.id)})}>{x.address}</Action>)}</Actions>}
    <Actions>
      <Action small disabled={busy} pressed={usage.allKeys} onPress={()=>setUsage({...usage,allKeys:true,keyIds:[]})}>{t("tplAllKeys")}</Action>
      <Action small disabled={busy} pressed={!usage.allKeys} onPress={()=>setUsage({...usage,allKeys:false})}>{t("tplSelectedKeys")}</Action>
    </Actions>
    {!usage.allKeys&&<Actions>{offered.map(x=><Action key={x.id} small disabled={busy} pressed={usage.keyIds.includes(x.id)}
      onPress={()=>setUsage({...usage,keyIds:toggle(usage.keyIds,x.id)})}>{x.name}</Action>)}</Actions>}
    <Action disabled={busy} onPress={()=>onSave(usage)}>{t("tplSaveUsage")}</Action>
  </Card>;
}

/** Templates of the organization. Nothing is kept in the browser. */
export function TemplatePanel({language,dark,busy,perform,platform,onSelect,onSignedOut}:{
  language:Language;dark:boolean;busy:boolean;perform:Perform;platform:boolean;
  onSelect:(section:Section)=>void;onSignedOut:()=>void;
}){
  const t:T=key=>translate(language,key);
  const services=useServices(language),target=useNewService(language,busy);
  const [loaded,setLoaded]=useState(false);
  const [off,setOff]=useState(false);
  const [list,setList]=useState<api.TemplateSummary[]>([]);
  const [more,setMore]=useState(false);
  const [name,setName]=useState("");
  const [opened,setOpened]=useState<Opened|null>(null);
  const [around,setAround]=useState<Around>({senders:[],keys:[],readiness:null});
  const [conflict,setConflict]=useState(false);
  const [archiving,setArchiving]=useState(false);
  const [generation,setGeneration]=useState(0);
  const unsaved=useRef<Record<string,Edits>>({});

  const load=async(after?:string)=>{
    let found:api.TemplateSummary[];
    try{found=await api.listTemplates(after,services.filter);}
    catch(failure){
      // The routes exist only where templates are switched on.
      if(!(failure instanceof api.ApiFailure&&failure.status===404))throw failure;
      setOff(true);setLoaded(true);return;
    }
    setOff(false);setList(old=>after?[...old,...found]:found);setMore(found.length===api.templatePageSize);setLoaded(true);
  };
  useAutoLoad(busy,perform,()=>load());

  const run=(action:()=>Promise<void>)=>void perform(async()=>{
    try{await action();}
    catch(failure){
      if(failure instanceof api.ApiFailure&&failure.code==="version_conflict")setConflict(true);
      throw failure;
    }
  },true);
  const open=async(id:string)=>{
    const found=await read(await api.readTemplate(id));
    // Only the senders and keys of its service can use it.
    const of=services.many?found.detail.serviceId:undefined;
    const senders=await api.listSenders(undefined,of),keys=await api.listKeys(undefined,of);
    const readiness=await api.readReadiness().catch(()=>null);
    setAround({senders,keys,readiness});setOpened(found);setConflict(false);setArchiving(false);
  };
  const show=async(detail:api.TemplateDetail,number?:number)=>setOpened(await read(detail,number));
  const create=()=>run(async()=>{
    const made=await api.createTemplate(name.trim(),target.id);
    setName("");
    setList(old=>[...old,made]);
    await api.createTemplateDraft(made.id,made.revision);
    await open(made.id);
  });
  // A new generation mounts the editor again, from what was just read.
  const reload=(id:string)=>run(async()=>{await open(id);unsaved.current={};setGeneration(x=>x+1);});
  const back=()=>{setOpened(null);setConflict(false);run(()=>load());};

  if(!loaded)return <YStack gap="$3"><Action disabled={busy} onPress={()=>run(()=>load())}>{t("loadTemplates")}</Action></YStack>;
  if(off)return <YStack gap="$3">
    <Card testID="templates-off">
      <Subtitle>{t("tplOffTitle")}</Subtitle>
      {platform?<>
        <Paragraph fontSize={14}>{t("tplOffOperator")}</Paragraph>
        <Paragraph fontSize={14}>{t("tplOffAzure")}</Paragraph>
        <Paragraph fontSize={14}>{t("tplOffDocker")}</Paragraph>
      </>:<Paragraph>{t("tplOffAsk")}</Paragraph>}
    </Card>
    <Action disabled={busy} onPress={()=>run(()=>load())}>{t("loadTemplates")}</Action>
  </YStack>;

  if(!opened)return <YStack gap="$3">
    <Muted>{t("tplIntro")}</Muted>
    <Action disabled={busy} onPress={()=>run(()=>load())}>{t("loadTemplates")}</Action>
    <Card>
      <Subtitle>{t("tplNew")}</Subtitle>
      <AdminField label={t("tplName")} value={name} onChange={setName} dark={dark} busy={busy} maxLength={80}/>
      <Muted>{t("tplNameHelp")}</Muted>
      {target.form}
      <Action kind="primary" disabled={busy||!api.validAdminName(name.trim())||!target.ready} onPress={create}>{t("tplCreate")}</Action>
    </Card>
    {list.length===0&&<Paragraph>{t("tplNone")}</Paragraph>}
    {list.map(x=><Card key={x.id} testID={"template-"+x.id} gap="$2">
      <XStack flexWrap="wrap" justifyContent="space-between" alignItems="center" gap="$2">
        <Paragraph fontWeight="700" style={{wordBreak:"break-word"}}>{x.name}</Paragraph>
        <Action small disabled={busy} label={t("tplOpen")+" "+x.name} onPress={()=>run(()=>open(x.id))}>{t("tplOpen")}</Action>
      </XStack>
      <Muted>{[x.archived?t("tplArchivedState"):x.currentVersion===null?t("tplNotPublished"):t("tplInUseVersion").replace("%v",String(x.currentVersion)),
        x.draftVersion!==null&&!x.archived?t("tplHasDraft"):""].filter(Boolean).join(" · ")}</Muted>
      <ServiceLabel language={language} id={x.serviceId}/>
    </Card>)}
    {more&&<Action disabled={busy} onPress={()=>run(()=>load(list.at(-1)!.id))}>{t("tplMore")}</Action>}
  </YStack>;

  const {detail,version,current}=opened;
  const key=version?[detail.id,version.number,version.state,generation].join(":"):"";
  return <YStack gap="$3">
    <Actions><Action disabled={busy} onPress={back}>{t("tplAll")}</Action></Actions>
    <Subtitle>{detail.name}</Subtitle>
    <ServiceLabel language={language} id={detail.serviceId}/>
    {detail.archived&&<Paragraph fontWeight="600">{t("tplArchived")}</Paragraph>}
    {conflict&&<Actions><Action kind="primary" disabled={busy} onPress={()=>reload(detail.id)}>{t("tplReload")}</Action></Actions>}
    {detail.versions.length>0&&<Card gap="$2">
      <Paragraph fontSize={14} fontWeight="700">{t("tplVersions")}</Paragraph>
      {[...detail.versions].reverse().map(x=><XStack key={x.number} testID={"version-"+x.number} flexWrap="wrap" alignItems="center" gap="$2">
        <Paragraph fontSize={14} fontWeight={x.number===version?.number?"700":"400"}>
          {[t("tplVersion")+" "+x.number,t(states[x.state]),x.number===detail.currentVersion?t("tplInUse"):""].filter(Boolean).join(" · ")}</Paragraph>
        {x.number!==version?.number&&<Action small kind="quiet" disabled={busy} onPress={()=>run(()=>show(detail,x.number))}>{t("tplShow")}</Action>}
        {x.state==="published"&&x.number!==detail.currentVersion&&!detail.archived&&<>
          <Action small disabled={busy} onPress={()=>run(async()=>show(await api.activateTemplateVersion(detail.id,x.number,detail.revision),version?.number))}>{t("tplUse")}</Action>
          <Action small kind="danger" disabled={busy} onPress={()=>run(async()=>show(await api.retireTemplateVersion(detail.id,x.number,detail.revision),version?.number))}>{t("tplRetire")}</Action>
        </>}
      </XStack>)}
    </Card>}
    {!detail.archived&&detail.draftVersion===null&&version?.state!=="draft"&&<Action disabled={busy} onPress={()=>run(async()=>{
      await show(await api.createTemplateDraft(detail.id,detail.revision,version?.number));
    })}>{t(version?"tplEditNew":"tplNewDraft")}</Action>}
    {version&&<TemplateEditor key={key} language={language} dark={dark} busy={busy} perform={perform} detail={detail} version={version}
      senders={around.senders} kept={unsaved.current[key]} keep={edits=>{unsaved.current[key]=edits;}}
      onSaved={stored=>setOpened(old=>old&&{...old,version:stored,detail:{...old.detail,
        versions:old.detail.versions.map(x=>x.number===stored.number?{...x,revision:stored.revision}:x)}})}
      onPublished={published=>show(published,version.number)} onConflict={()=>setConflict(true)}
      onSelect={onSelect} onSignedOut={onSignedOut}/>}
    {!detail.archived&&<>
      <Card testID="template-api">
        <Subtitle>{t("tplApiTitle")}</Subtitle>
        {current?<>
          <Muted>{t("tplApiHelp")}</Muted>
          <CopyField block language={language} label={t("tplApiRequest")} value={command(detail,current,around)}/>
        </>:<Muted>{t("tplApiUnpublished")}</Muted>}
      </Card>
      <Usage key={detail.id+":"+generation} detail={detail} senders={around.senders} keys={around.keys} t={t} busy={busy}
        onSave={usage=>run(async()=>show(await api.setTemplateUsage(detail.id,detail.revision,usage),version?.number))}/>
      {archiving?<Card>
        <Paragraph>{t("tplArchiveWarning")}</Paragraph>
        <Actions>
          <Action kind="danger" disabled={busy} onPress={()=>run(async()=>{
            await show(await api.archiveTemplate(detail.id,detail.revision),version?.number);setArchiving(false);
          })}>{t("tplConfirmArchive")}</Action>
          <Action disabled={busy} onPress={()=>setArchiving(false)}>{t("cancel")}</Action>
        </Actions>
      </Card>:<Action kind="danger" disabled={busy} onPress={()=>setArchiving(true)}>{t("tplArchive")}</Action>}
    </>}
  </YStack>;
}
