import React,{useState} from "react";
import {Paragraph,YStack} from "tamagui";
import {AdminField} from "./AdminField";
import * as api from "./api";
import {CopyField} from "./CopyField";
import {Language,TextKey,translate} from "./i18n";
import {Choice,MailOff,useMailLoad} from "./mailUi";
import {Action,Actions,Card,Muted,Subtitle} from "./ui";
import {Perform} from "./useAutoLoad";

type Props={language:Language;dark:boolean;busy:boolean;perform:Perform;onClose:()=>void};
type Providers=Awaited<ReturnType<typeof api.listIdentityProviders>>;
const empty={name:"",issuer:"",clientId:"",audiences:"",requiredScope:"",algorithms:["RS256"],linkByEmail:false,enabled:true};
const value=(form:typeof empty):api.IdentityProviderValue=>({
  name:form.name.trim(),issuer:form.issuer.trim(),clientId:form.clientId.trim()||null,
  audiences:form.audiences.split(/[\s,]+/).filter(x=>x),requiredScope:form.requiredScope.trim()||null,
  algorithms:api.signingAlgorithms.filter(x=>form.algorithms.includes(x)),linkByEmail:form.linkByEmail,enabled:form.enabled});

/** The organization's identity providers: how its people sign in besides app passwords. */
export function IdentityProviderPanel({language,dark,busy,perform,onClose}:Props){
  const [site,setData]=useState<Providers|null>(null);
  const [form,setForm]=useState(empty);
  const [editing,setEditing]=useState<string|null>(null);
  const [removing,setRemoving]=useState<string|null>(null);
  const [checked,setChecked]=useState<{id:string;reachable:boolean}|null>(null);
  const t=(key:TextKey)=>translate(language,key);
  const {state,reload}=useMailLoad(busy,perform,async()=>{setData(await api.listIdentityProviders());setRemoving(null);});
  const change=(work:()=>Promise<void>)=>void perform(async()=>{await work();await reload();},true);
  const close=()=>{setForm(empty);setEditing(null);};
  const edit=(x:api.IdentityProvider)=>{
    setEditing(x.id);
    setForm({...x,clientId:x.clientId??"",audiences:x.audiences.join(" "),requiredScope:x.requiredScope??""});
  };
  const save=()=>change(async()=>{
    if(editing)await api.updateIdentityProvider(editing,value(form));else await api.createIdentityProvider(value(form));
    close();setChecked(null);
  });
  const field=(label:TextKey,key:"name"|"issuer"|"clientId"|"audiences"|"requiredScope",length:number)=>
    <AdminField label={t(label)} value={form[key]} onChange={entry=>setForm(old=>({...old,[key]:entry}))} dark={dark} busy={busy} maxLength={length}/>;
  // The page's own ID token has the client as its audience: only a scope tells a mail program's token from it.
  const scopeNeeded=!!form.clientId.trim()&&value(form).audiences.includes(form.clientId.trim())&&!form.requiredScope.trim();
  const complete=!!form.name.trim()&&form.issuer.trim().startsWith("https://")&&!!(form.clientId.trim()||form.audiences.trim())&&!scopeNeeded;

  if(state==="off")return <MailOff language={language}/>;
  const providers=site?.providers??[];
  return <YStack gap="$3">
    <Action kind="quiet" disabled={busy} onPress={onClose}>{t("apBack")}</Action>
    <Subtitle>{t("idTitle")}</Subtitle>
    <Muted>{t("idIntro")}</Muted>
    {state==="ready"&&site&&<>
      <Card>
        {site.redirectUri?<>
          <Paragraph>{t("idRegister")}</Paragraph>
          <CopyField language={language} label={t("idRedirect")} value={site.redirectUri} block/>
        </>:<Paragraph>{t("idNoRedirect")}</Paragraph>}
        <Muted>{t("idEntra")}</Muted>
      </Card>
      {providers.length===0&&<Paragraph>{t("idNone")}</Paragraph>}
      {providers.map(x=><Card key={x.id}>
        <Paragraph fontSize={17} fontWeight="700">{x.name}</Paragraph>
        <Paragraph>{x.issuer}</Paragraph>
        {x.clientId&&<Muted>{t("idClient")+": "+x.clientId}</Muted>}
        {x.audiences.length>0&&<Muted>{t("idAudiences")+": "+x.audiences.join(", ")}</Muted>}
        <Muted>{t(x.enabled?"enabled":"disabled")+(x.linkByEmail?" · "+t("idByEmail"):"")}</Muted>
        {checked?.id===x.id&&<Paragraph aria-live="polite">{t(checked.reachable?"idReachable":"idUnreachable")}</Paragraph>}
        {removing===x.id?<>
          <Paragraph>{t("idRemoveTell")}</Paragraph>
          <Actions>
            <Action kind="danger" disabled={busy} onPress={()=>change(()=>api.deleteIdentityProvider(x.id))}>{t("idConfirmRemoval")}</Action>
            <Action kind="quiet" disabled={busy} onPress={()=>setRemoving(null)}>{t("cancel")}</Action>
          </Actions>
        </>:<Actions>
          <Action disabled={busy} label={t("idCheck")+" "+x.name} onPress={()=>void perform(async()=>
            setChecked({id:x.id,reachable:await api.checkIdentityProvider(x.id)}),true)}>{t("idCheck")}</Action>
          <Action disabled={busy} label={t("idEdit")+" "+x.name} onPress={()=>edit(x)}>{t("idEdit")}</Action>
          <Action disabled={busy} label={t(x.enabled?"disable":"enable")+" "+x.name} onPress={()=>change(()=>{
            const {id,...rest}=x;
            return api.updateIdentityProvider(id,{...rest,enabled:!x.enabled});
          })}>{t(x.enabled?"disable":"enable")}</Action>
          <Action disabled={busy} label={t("idRemove")+" "+x.name} onPress={()=>setRemoving(x.id)}>{t("idRemove")}</Action>
        </Actions>}
      </Card>)}
      {!editing&&providers.length>=3?<Muted>{t("idLimit")}</Muted>:<Card>
        <Subtitle>{t(editing?"idChange":"idNew")}</Subtitle>
        {field("idName","name",100)}
        {editing?<Muted>{t("idIssuerKept")+" "+form.issuer}</Muted>:field("idIssuer","issuer",300)}
        {field("idClientId","clientId",255)}
        {field("idAudienceList","audiences",1000)}
        <Muted>{t("idAudienceHelp")}</Muted>
        {field("idScope","requiredScope",100)}
        {scopeNeeded&&<Paragraph aria-live="polite">{t("idScopeNeeded")}</Paragraph>}
        <Paragraph fontSize={14} fontWeight="600">{t("idAlgorithms")}</Paragraph>
        <Actions>{api.signingAlgorithms.map(name=><Choice key={name} disabled={busy} chosen={form.algorithms.includes(name)}
          onPress={()=>setForm(old=>({...old,algorithms:old.algorithms.includes(name)?old.algorithms.filter(x=>x!==name):[...old.algorithms,name]}))}>{name}</Choice>)}</Actions>
        <Choice disabled={busy} chosen={form.linkByEmail} onPress={()=>setForm(old=>({...old,linkByEmail:!old.linkByEmail}))}>{t("idLinkByEmail")}</Choice>
        <Muted>{t("idLinkByEmailHelp")}</Muted>
        <Actions>
          <Action kind="primary" disabled={busy||!complete||form.algorithms.length===0} onPress={save}>{t(editing?"idSave":"idAdd")}</Action>
          {editing&&<Action kind="quiet" disabled={busy} onPress={close}>{t("cancel")}</Action>}
        </Actions>
      </Card>}
    </>}
  </YStack>;
}

/** How one mail user signs in without an app password: a one-time code, or an identity of a provider. */
export function UserSignInPanel({language,dark,busy,perform,onClose,user}:Props&{user:api.MailUser}){
  const [data,setData]=useState<{site:Providers;links:api.LinkedIdentity[]}|null>(null);
  const [invitation,setInvitation]=useState<Awaited<ReturnType<typeof api.createInvitation>>|null>(null);
  const [provider,setProvider]=useState<string|null>(null);
  const [subject,setSubject]=useState("");
  const [unlinking,setUnlinking]=useState<string|null>(null);
  const t=(key:TextKey)=>translate(language,key);
  const when=(date:string)=>new Date(date).toLocaleString(language);
  const {state,reload}=useMailLoad(busy,perform,async()=>{
    const [site,links]=await Promise.all([api.listIdentityProviders(),api.listIdentities(user.id)]);
    setData({site,links});setUnlinking(null);
  });
  const change=(work:()=>Promise<void>)=>void perform(async()=>{await work();await reload();},true);

  if(state==="off")return <MailOff language={language}/>;
  return <YStack gap="$3">
    <Action kind="quiet" disabled={busy} onPress={onClose}>{t("apBack")}</Action>
    <Subtitle>{user.displayName}</Subtitle>
    {state==="ready"&&data&&<>
      <Card>
        <Subtitle>{t("idCodeTitle")}</Subtitle>
        {!data.site.userPageUrl&&<Paragraph>{t("idNoPage")}</Paragraph>}
        {invitation?<>
          <Paragraph accessibilityRole="alert">{t("idCodeOnce")}</Paragraph>
          <CopyField language={language} label={t("userCode")} value={invitation.code} block/>
          <CopyField language={language} label={t("idPageAddress")} value={invitation.url} block/>
          <Muted>{t("apExpires")+": "+when(invitation.expiresAt)}</Muted>
          <Action kind="primary" onPress={()=>setInvitation(null)}>{t("apCopied")}</Action>
        </>:<>
          <Paragraph testID="invitation-notice">{user.displayName+" "+t("idInviteTell")}</Paragraph>
          <Action kind="primary" disabled={busy||!data.site.userPageUrl} onPress={()=>void perform(async()=>
            setInvitation(await api.createInvitation(user.id)),true)}>{t("idCreateCode")}</Action>
        </>}
      </Card>
      <Card>
        <Subtitle>{t("idLinks")}</Subtitle>
        {data.links.length===0&&<Paragraph>{t("idNoLinks")}</Paragraph>}
        {data.links.map(x=><YStack key={x.id} gap="$2">
          <Paragraph fontWeight="700">{x.subject}</Paragraph>
          <Muted>{x.providerName+" · "+t(x.createdBy==="email"?"idLinkedByEmail":"idLinkedByAdministrator")+" · "+when(x.createdAt)}</Muted>
          <Muted>{x.lastUsedAt?t("apLastUsed")+": "+when(x.lastUsedAt):t("apNeverUsed")}</Muted>
          {unlinking===x.id?<Actions>
            <Action kind="danger" disabled={busy} onPress={()=>change(()=>api.unlinkIdentity(x.id))}>{t("idConfirmUnlink")}</Action>
            <Action kind="quiet" disabled={busy} onPress={()=>setUnlinking(null)}>{t("cancel")}</Action>
          </Actions>:<Action disabled={busy} label={t("idUnlink")+" "+x.subject} onPress={()=>setUnlinking(x.id)}>{t("idUnlink")}</Action>}
        </YStack>)}
        {data.site.providers.length===0?<Muted>{t("idAddProviderFirst")}</Muted>:<>
          <Muted>{t("idSubjectHelp")}</Muted>
          <Actions>{data.site.providers.map(x=><Choice key={x.id} disabled={busy} chosen={provider===x.id} onPress={()=>setProvider(x.id)}>{x.name}</Choice>)}</Actions>
          <AdminField label={t("idSubject")} value={subject} onChange={setSubject} dark={dark} busy={busy} maxLength={255}/>
          <Action disabled={busy||!provider||!subject.trim()} onPress={()=>change(async()=>{
            await api.linkIdentity(user.id,provider!,subject.trim());setSubject("");setProvider(null);
          })}>{t("idLink")}</Action>
        </>}
      </Card>
    </>}
  </YStack>;
}
