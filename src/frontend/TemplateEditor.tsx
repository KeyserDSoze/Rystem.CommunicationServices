import React,{createElement,useEffect,useRef,useState} from "react";
import {Platform,TextInput} from "react-native";
import {Paragraph,XStack,YStack} from "tamagui";
import {Action,Actions,Card,Muted,Subtitle,palette,useColors} from "./ui";
import {AdminField} from "./AdminField";
import {Perform} from "./useAutoLoad";
import * as api from "./api";
import {Language,TextKey,translate} from "./i18n";
import {errorKey} from "./errors";
import {Section} from "./PortalNavigation";
import {Headline,useFollow} from "./MessagesPanel";
import {Field,Value,fieldsOf,fill,previewDocument} from "./templateContent";

/** What is on screen and not yet saved, kept in memory while another version is looked at. */
export interface Edits {subject:string;html:string;text:string;values:unknown}
type T=(key:TextKey)=>string;
type Part="subject"|"html"|"text";
type Problem={text:string;part?:Part;line?:number;variable?:string};
type Refusal={text:string;links:{section:Section;label:TextKey}[]};

const warnings:Record<string,TextKey>={http_link:"warnHttpLink",script:"warnScript",form:"warnForm",frame:"warnFrame",
  object:"warnObject",generated_text:"warnGeneratedText",near_limit:"warnNearLimit"};
const problemAt:Record<Part,TextKey>={subject:"tplProblemSubject",html:"tplProblemHtml",text:"tplProblemText"};
const reasons=["unclosed_tag","unclosed_block","unexpected_end","mismatched_end","unexpected_else","empty_name","invalid_name",
  "unknown_tag","unknown_system_value","this_outside_each","block_too_deep","too_many_nodes","source_too_large","invalid_characters",
  "empty_part","body_required","text_part_required","placeholder_in_tag","placeholder_unquoted_value","placeholder_in_comment",
  "placeholder_in_raw_text","placeholder_in_forbidden_element","placeholder_in_forbidden_attribute","ambiguous_markup",
  "unsupported_markup","url_prefix_required","block_in_url","block_crosses_position"];
const renderProblems:Partial<Record<api.ErrorCode,TextKey>>={template_rendered_too_large:"tplTooLarge",
  template_rendered_empty:"tplEmpty",invalid_rendered_subject:"tplBadSubject",invalid_template_variables:"tplBadValues"};

/** A refusal about the template or its values, in plain words with the place to look at. */
function problemOf(failure:unknown,t:T):Problem|null{
  if(!(failure instanceof api.ApiFailure)||!failure.code)return null;
  const {variable,part,line,column,reason}=failure.detail??{};
  if(failure.code==="invalid_template"&&part){
    const why=reason&&reasons.includes(reason)?t(("why_"+reason) as TextKey):t("tplWhyOther").replace("%r",reason??"");
    return {text:t(problemAt[part]).replace("%l",String(line??1)).replace("%c",String(column??1))+" "+why,part,line};
  }
  if(failure.code==="missing_template_variable"||failure.code==="invalid_template_variable"){
    const missing=failure.code==="missing_template_variable";
    return variable?{text:t(missing?"tplMissing":"tplInvalidValue").replace("%v",variable),variable}
      :{text:t(missing?"tplMissingAny":"tplInvalidAny")};
  }
  const text=renderProblems[failure.code];
  return text?{text:t(text)}:null;
}

function refusalOf(failure:unknown,t:T):Refusal|null{
  if(!(failure instanceof api.ApiFailure))return null;
  const said=(links:Refusal["links"]=[])=>({text:t(errorKey(failure)),links});
  switch(failure.code){
    case "recipient_invalid": case "template_sender_not_allowed": case "template_unavailable": case "idempotency_conflict":
    case "content_rejected": case "content_check_unavailable": return said();
    case "recipient_suppressed": case "sending_on_hold": return said([{section:"suppressions",label:"openSuppressions"}]);
    case "sender_not_ready": case "sender_domain_not_ready": return said([{section:"domains",label:"openDomains"}]);
    case "transport_not_configured": return said([{section:"delivery",label:"openDelivery"}]);
    case "subscription_inactive": return said([{section:"subscription",label:"openSubscription"}]);
    case "test_limit_reached": return failure.retryAfter
      ?{text:t("testLimit").replace("%m",String(Math.ceil(failure.retryAfter/60))),links:[]}:said();
    default: return null;
  }
}

const Source=React.forwardRef<TextInput,{label:string;value:string;onChange:(value:string)=>void;editable:boolean;dark:boolean;
  rows?:number;maxLength:number}>(function Source({label,value,onChange,editable,dark,rows,maxLength},ref){
  const c=palette(dark);
  return <YStack gap="$1.5" width="100%">
    <Paragraph fontSize={14} fontWeight="600">{label}</Paragraph>
    <TextInput ref={ref} accessibilityLabel={label} value={value} onChangeText={onChange} editable={editable} maxLength={maxLength}
      multiline={!!rows} numberOfLines={rows} autoCapitalize="none" autoCorrect={false} autoComplete="off" spellCheck={false}
      style={{minHeight:rows?rows*19:42,width:"100%",paddingVertical:10,paddingHorizontal:12,borderWidth:1,borderRadius:8,
        fontSize:rows?13:14,lineHeight:rows?19:undefined,fontFamily:rows?"monospace":undefined,borderColor:editable?c.strong:c.border,
        color:c.text,backgroundColor:editable?c.surface:c.subtle}}/>
  </YStack>;
});

/** The example values, one field for each name of the template. */
function Values({fields,values,onChange,t,dark,busy,register}:{
  fields:Field[];values:{[name:string]:Value};onChange:(values:{[name:string]:Value})=>void;t:T;dark:boolean;busy:boolean;
  register:(variable:string,input:TextInput|null)=>void;
}){
  const c=palette(dark);
  const input=(label:string,variable:string,value:Value,change:(value:string)=>void)=>
    <YStack key={label} gap="$1.5" width="100%" maxWidth={480}>
      <Paragraph fontSize={14} fontWeight="600" style={{wordBreak:"break-word"}}>{label}</Paragraph>
      <TextInput ref={found=>register(variable,found)} accessibilityLabel={label} value={String(value)} onChangeText={change}
        editable={!busy} maxLength={8192} autoCapitalize="none" autoCorrect={false} autoComplete="off"
        style={{minHeight:42,paddingVertical:10,paddingHorizontal:12,borderWidth:1,borderRadius:8,fontSize:14,borderColor:c.strong,color:c.text,backgroundColor:c.surface}}/>
    </YStack>;
  const list=(level:Field[],data:{[name:string]:Value},set:(data:{[name:string]:Value})=>void,prefix:string):React.ReactNode=>
    level.map(field=>{
      const label=prefix+(prefix?field.name:field.path);
      const value=data[field.name],put=(next:Value)=>set({...data,[field.name]:next});
      if(field.kind==="flag")return <Actions key={field.path}>
        <Action small disabled={busy} pressed={value===true} label={field.path} onPress={()=>put(value!==true)}>
          {t("tplFlag")+" "+field.path+": "+t(value===true?"tplYes":"tplNo")}</Action>
      </Actions>;
      if(field.kind==="group")return <React.Fragment key={field.path}>
        {list(field.fields,value as {[name:string]:Value},put,prefix?label+".":"")}
      </React.Fragment>;
      if(field.kind==="list"){
        const items=value as Value[],of=(index:number)=>label+" "+(index+1);
        return <YStack key={field.path} gap="$2" paddingLeft="$3" borderLeftWidth={2} borderColor={c.border as never}>
          {items.map((item,index)=><YStack key={index} gap="$2">
            {field.fields.length
              ?list(field.fields,item as {[name:string]:Value},next=>put(items.map((x,i)=>i===index?next:x)),of(index)+": ")
              :input(of(index),field.path,item,next=>put(items.map((x,i)=>i===index?next:x)))}
            <Actions><Action small kind="quiet" disabled={busy} onPress={()=>put(items.filter((_,i)=>i!==index))}>
              {t("tplRemoveItem")+" "+of(index)}</Action></Actions>
          </YStack>)}
          <Actions><Action small disabled={busy||items.length>=100}
            onPress={()=>put([...items,field.fields.length?fill(field.fields,undefined):field.name])}>{t("tplAddItem")+" "+label}</Action></Actions>
        </YStack>;
      }
      return input(label,field.path,value,put);
    });
  return <YStack gap="$3">{list(fields,values,onChange,"")}</YStack>;
}

function Preview({preview,t,dark}:{preview:api.TemplatePreview;t:T;dark:boolean}){
  const c=palette(dark);
  return <Card testID="template-preview">
    <Subtitle>{t("tplPreview")}</Subtitle>
    <Paragraph style={{wordBreak:"break-word"}}><Paragraph fontWeight="700">{t("tplPreviewSubject")}</Paragraph> {preview.subject}</Paragraph>
    {preview.warnings.filter(x=>warnings[x]).map(x=><Paragraph key={x} fontSize={14} color={c.warn as never}>{t(warnings[x])}</Paragraph>)}
    {preview.htmlBody!==null&&Platform.OS==="web"&&<YStack gap="$1">
      {createElement("iframe",{sandbox:"",srcDoc:previewDocument(preview.htmlBody),title:t("tplPreviewHtml"),
        style:{width:"100%",height:420,border:"1px solid "+c.border,borderRadius:8,background:"#ffffff"}})}
      <Muted>{t("tplPreviewSafe")}</Muted>
    </YStack>}
    {preview.textBody!==null&&<YStack gap="$1">
      <Paragraph fontSize={14} fontWeight="700">{t("tplPreviewText")}</Paragraph>
      <Paragraph fontSize={13} lineHeight={20} style={{whiteSpace:"pre-wrap",wordBreak:"break-word",fontFamily:"monospace"}}>{preview.textBody}</Paragraph>
    </YStack>}
  </Card>;
}

/** One version: its content, example values, preview and test send. */
export function TemplateEditor({language,dark,busy,perform,detail,version,senders,kept,keep,onSaved,onPublished,onConflict,onSelect,onSignedOut}:{
  language:Language;dark:boolean;busy:boolean;perform:Perform;detail:api.TemplateDetail;version:api.TemplateVersion;senders:api.Sender[];
  kept?:Edits;keep:(edits:Edits)=>void;onSaved:(version:api.TemplateVersion)=>void;
  onPublished:(detail:api.TemplateDetail)=>Promise<void>;onConflict:()=>void;
  onSelect:(section:Section)=>void;onSignedOut:()=>void;
}){
  const t:T=key=>translate(language,key);
  const c=useColors();
  const [edits,setEdits]=useState<Edits>(()=>kept??{subject:version.subject??"",html:version.htmlBody??"",
    text:version.textBody??"",values:version.sampleVariables});
  const [preview,setPreview]=useState<api.TemplatePreview|null>(null);
  const [problem,setProblem]=useState<Problem|null>(null);
  const [saved,setSaved]=useState(false);
  const [sender,setSender]=useState("");
  const [recipient,setRecipient]=useState("");
  const [refusal,setRefusal]=useState<Refusal|null>(null);
  const [follow,setFollow]=useState({id:"",round:0});
  const [followed,setFollowed]=useState<api.Message|null>(null);
  // A test whose answer was lost is repeated under the same identifier, so it cannot be sent twice.
  const attempt=useRef<{content:string;id:string}|null>(null);
  const subjectInput=useRef<TextInput>(null),htmlInput=useRef<TextInput>(null),textInput=useRef<TextInput>(null);
  const valueInputs=useRef<Record<string,TextInput|null>>({});

  const draft=version.state==="draft"&&!detail.archived;
  const fields=fieldsOf(version),values=fill(fields,edits.values);
  const dirty=draft&&(edits.subject!==(version.subject??"")||edits.html!==(version.htmlBody??"")||edits.text!==(version.textBody??"")||
    JSON.stringify(values)!==JSON.stringify(fill(fields,version.sampleVariables)));
  useEffect(()=>{keep(edits);},[edits]);
  const edit=(change:Partial<Edits>)=>{setEdits(old=>({...old,...change}));setPreview(null);setSaved(false);};
  const stopped=useFollow(follow.id,follow.round,setFollowed,onSignedOut);

  const save=async():Promise<api.TemplateVersion>=>{
    const stored=await api.saveTemplateDraft(detail.id,version.revision,{subject:edits.subject,htmlBody:edits.html,textBody:edits.text,
      ...(fields.length?{sampleVariables:values}:{})});
    setEdits(old=>({...old,values}));
    onSaved(stored);
    return stored;
  };
  const current=async()=>{
    const stored=dirty?await save():version;
    return {stored,variables:fill(fieldsOf(stored),values)};
  };
  const run=(action:()=>Promise<void>)=>void perform(async()=>{
    setProblem(null);setRefusal(null);setSaved(false);
    try{await action();}
    catch(failure){
      const found=problemOf(failure,t);
      if(found){setProblem(found);return;}
      if(failure instanceof api.ApiFailure&&failure.code==="version_conflict")onConflict();
      throw failure;
    }
  },true);
  const show=()=>run(async()=>{
    setPreview(null);
    const {stored,variables}=await current();
    setPreview(await api.previewTemplate(detail.id,stored.number,variables));
  });
  const publish=()=>run(async()=>{
    const {stored}=await current();
    await onPublished(await api.publishTemplate(detail.id,stored.revision));
  });

  const usable=senders.filter(x=>x.enabled&&(detail.usage.allSenders||detail.usage.senderIds.includes(x.id)));
  const chosen=usable.some(x=>x.id===sender)?sender:usable.length===1?usable[0].id:"";
  const send=()=>run(async()=>{
    const {stored,variables}=await current();
    const content=JSON.stringify([stored.number,stored.revision,chosen,recipient.trim(),variables]);
    if(attempt.current?.content!==content)attempt.current={content,id:crypto.randomUUID()};
    let id:string;
    try{id=await api.testTemplate(detail.id,stored.number,chosen,recipient.trim(),variables,attempt.current.id);}
    catch(failure){
      const found=refusalOf(failure,t);
      if(!found)throw failure;
      setRefusal(found);return;
    }
    attempt.current=null;
    setFollowed(null);setFollow(old=>({id,round:old.round+1}));
  });

  const goTo=()=>{
    if(problem?.variable){valueInputs.current[problem.variable]?.focus();return;}
    if(!problem?.part)return;
    const input=(problem.part==="subject"?subjectInput:problem.part==="html"?htmlInput:textInput).current as unknown as HTMLTextAreaElement|null;
    if(!input)return;
    const lines=input.value.split("\n"),line=Math.min(problem.line??1,lines.length);
    const start=lines.slice(0,line-1).reduce((total,x)=>total+x.length+1,0);
    input.focus();input.setSelectionRange(start,start+lines[line-1].length);
  };
  const empty=!edits.subject.trim()||!edits.html&&!edits.text;

  return <YStack gap="$3">
    <Card>
      <Subtitle>{t("tplVersion")+" "+version.number}</Subtitle>
      <Muted>{t(draft?"tplSyntax":version.state==="draft"?"tplArchived":"tplReadOnly")}</Muted>
      <Source ref={subjectInput} label={t("tplSubject")} value={edits.subject} onChange={subject=>edit({subject})} editable={draft&&!busy} dark={dark} maxLength={500}/>
      <Source ref={htmlInput} label={t("tplHtml")} value={edits.html} onChange={html=>edit({html})} editable={draft&&!busy} dark={dark} rows={12} maxLength={49152}/>
      <Source ref={textInput} label={t("tplText")} value={edits.text} onChange={text=>edit({text})} editable={draft&&!busy} dark={dark} rows={5} maxLength={32768}/>
      {draft&&<Muted>{t("tplTextHelp")}</Muted>}
    </Card>
    <Card testID="example-values">
      <Subtitle>{t("tplExamples")}</Subtitle>
      {fields.length===0?<Muted>{t("tplNoValues")}</Muted>:<>
        <Muted>{t("tplExamplesHelp")}</Muted>
        <Values fields={fields} values={values} onChange={next=>edit({values:next})} t={t} dark={dark} busy={busy}
          register={(variable,input)=>{valueInputs.current[variable]=input;}}/>
      </>}
    </Card>
    {problem&&<YStack testID="template-problem" gap="$2" padding="$3" borderWidth={2} borderRadius={8} borderColor={c.bad as never}>
      <Paragraph accessibilityRole="alert" fontWeight="600">{problem.text}</Paragraph>
      {(problem.part||problem.variable&&valueInputs.current[problem.variable])&&<Actions>
        <Action onPress={goTo}>{problem.variable?t("tplGoToValue"):t("tplGoToLine").replace("%l",String(problem.line??1))}</Action>
      </Actions>}
    </YStack>}
    <Actions>
      {draft&&<Action disabled={busy} onPress={()=>run(async()=>{await save();setSaved(true);})}>{t("tplSave")}</Action>}
      <Action disabled={busy} onPress={show}>{t(draft?"tplSavePreview":"tplPreview")}</Action>
      {draft&&<Action kind="primary" disabled={busy||empty} onPress={publish}>{t("tplPublish")}</Action>}
    </Actions>
    {draft&&<Muted>{t("tplPublishHelp")}</Muted>}
    {saved&&<Paragraph aria-live="polite">{t("tplSaved")}</Paragraph>}
    {preview&&<Preview preview={preview} t={t} dark={dark}/>}
    {!detail.archived&&version.state!=="retired"&&<Card testID="template-test">
      <Subtitle>{t("tplTestTitle")}</Subtitle>
      <Muted>{t("tplTestIntro")}</Muted>
      {usable.length===0?<>
        <Paragraph>{t("tplTestNoSender")}</Paragraph>
        <Actions><Action disabled={busy} onPress={()=>onSelect("senders")}>{t("openSenders")}</Action></Actions>
      </>:<>
        <Paragraph fontSize={14} fontWeight="600">{t("testFrom")}</Paragraph>
        <Actions>{usable.map(x=><Action key={x.id} disabled={busy} pressed={chosen===x.id} onPress={()=>setSender(x.id)}>{x.address}</Action>)}</Actions>
        <AdminField label={t("testTo")} value={recipient} onChange={setRecipient} dark={dark} busy={busy} maxLength={254} keyboardType="email-address"/>
        <Action kind="primary" disabled={busy||!chosen||!recipient.trim()} onPress={send}>{t("testSend")}</Action>
      </>}
      {refusal&&<YStack gap="$2">
        <Paragraph accessibilityRole="alert" fontWeight="600">{refusal.text}</Paragraph>
        <Actions>{refusal.links.map(x=><Action key={x.section} disabled={busy} onPress={()=>onSelect(x.section)}>{t(x.label)}</Action>)}</Actions>
      </YStack>}
      {follow.id&&<YStack testID="template-test-status" gap="$2" aria-live="polite">
        <Paragraph fontSize={14} fontWeight="600">{t("testStatus")}</Paragraph>
        {followed?<Headline message={followed} t={t}/>:!stopped&&<Paragraph>{t("followChecking")}</Paragraph>}
        {stopped&&<Paragraph>{t(stopped)}</Paragraph>}
        <XStack><Action disabled={busy} onPress={()=>onSelect("messages")}>{t("openMessages")}</Action></XStack>
      </YStack>}
    </Card>}
  </YStack>;
}
