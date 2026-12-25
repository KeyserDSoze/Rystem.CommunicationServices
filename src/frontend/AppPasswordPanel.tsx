import React,{useState} from "react";
import {Paragraph,YStack} from "tamagui";
import {AdminField} from "./AdminField";
import * as api from "./api";
import {CopyField} from "./CopyField";
import {Language,TextKey,translate} from "./i18n";
import {Choice,MailOff,useMailLoad} from "./mailUi";
import {Action,Actions,Card,Muted,Subtitle} from "./ui";
import {Perform} from "./useAutoLoad";

const lifetimes=[[null,"apNoExpiry"],[90,"apDays90"],[365,"apYear"]] as const;

/** What one mail user needs in a mail program: the settings, and a password for each device. */
export function AppPasswordPanel({language,dark,busy,perform,user,onClose}:{
  language:Language;dark:boolean;busy:boolean;perform:Perform;user:api.MailUser;onClose:()=>void;
}){
  const [passwords,setPasswords]=useState<api.AppPassword[]>([]);
  const [connection,setConnection]=useState<api.MailConnection|null>(null);
  const [addresses,setAddresses]=useState<string[]>([]);
  // The user is told about every app password in a mailbox of their own; without one there is none to issue.
  const [reachable,setReachable]=useState(false);
  const [name,setName]=useState("");
  const [scopes,setScopes]=useState<api.MailScope[]>(["imap","smtp"]);
  const [days,setDays]=useState<number|null>(null);
  const [secret,setSecret]=useState<string|null>(null);
  const [revoking,setRevoking]=useState<string|null>(null);
  const t=(key:TextKey)=>translate(language,key);
  const when=(value:string)=>new Date(value).toLocaleString(language);
  const {state,reload}=useMailLoad(busy,perform,async()=>{
    const [list,settings,boxes]=await Promise.all([api.listAppPasswords(user.id),api.readMailConnection(),api.listMailboxes()]);
    setPasswords(list);setConnection(settings);setRevoking(null);
    setAddresses(boxes.filter(x=>x.ownerUserId===user.id&&x.enabled).map(x=>x.address));
    setReachable(boxes.some(x=>x.ownerUserId===user.id));
  });
  const toggle=(scope:api.MailScope)=>setScopes(old=>old.includes(scope)?old.filter(x=>x!==scope):[...old,scope]);
  const create=()=>void perform(async()=>{
    const password=await api.createAppPassword(user.id,name.trim(),(["imap","smtp"] as const).filter(x=>scopes.includes(x)),days);
    setSecret(password);setName("");setScopes(["imap","smtp"]);setDays(null);
    await reload();
  },true);
  const server=(label:TextKey,host:string,port:TextKey)=><YStack gap="$1">
    <CopyField language={language} label={t(label)} value={host}/>
    <Muted>{t(port)}</Muted>
  </YStack>;

  if(state==="off")return <MailOff language={language}/>;
  return <YStack gap="$3">
    <Action kind="quiet" disabled={busy} onPress={onClose}>{t("apBack")}</Action>
    <Subtitle>{user.displayName}</Subtitle>
    <Muted>{t("apIntro")}</Muted>
    {state==="ready"&&connection&&<>
      <Card testID="mail-connection">
        <Subtitle>{t("apConnectTitle")}</Subtitle>
        {addresses.length===0&&<Paragraph>{t("apNoMailbox")}</Paragraph>}
        {!connection.imap&&!connection.submission?<Paragraph>{t("apNotSet")}</Paragraph>:<>
          <Paragraph>{t("apSteps")}</Paragraph>
          {addresses.map(address=><CopyField key={address} language={language} label={t("apAddress")} value={address}/>)}
          {connection.imap&&server("apIncoming",connection.imap.host,"apIncomingPort")}
          {connection.submission?server("apOutgoing",connection.submission.host,"apOutgoingPort"):<Paragraph>{t("apNoOutgoing")}</Paragraph>}
          <Paragraph>{t("apPasswordNote")}</Paragraph>
        </>}
      </Card>
      <Subtitle>{t("apTitle")}</Subtitle>
      {secret?<Card>
        <Paragraph accessibilityRole="alert">{t("apOnce")}</Paragraph>
        <CopyField language={language} label={t("apSecret")} value={secret} block/>
        <Action kind="primary" onPress={()=>setSecret(null)}>{t("apCopied")}</Action>
      </Card>:<Card>
        <Subtitle>{t("apNew")}</Subtitle>
        <AdminField label={t("apName")} value={name} onChange={setName} dark={dark} busy={busy} maxLength={100}/>
        <Actions>
          <Choice disabled={busy} chosen={scopes.includes("imap")} onPress={()=>toggle("imap")}>{t("apScopeImap")}</Choice>
          <Choice disabled={busy} chosen={scopes.includes("smtp")} onPress={()=>toggle("smtp")}>{t("apScopeSmtp")}</Choice>
        </Actions>
        <Paragraph fontSize={14} fontWeight="600">{t("apExpiry")}</Paragraph>
        <Actions>{lifetimes.map(([value,label])=><Choice key={label} disabled={busy} chosen={days===value} onPress={()=>setDays(value)}>{t(label)}</Choice>)}</Actions>
        <Paragraph testID="app-password-notice">{user.displayName+" "+t("apTell")}</Paragraph>
        <Action kind="primary" disabled={busy||!reachable||!name.trim()||scopes.length===0} onPress={create}>{t("apCreate")}</Action>
      </Card>}
      {passwords.length===0&&<Paragraph>{t("apNone")}</Paragraph>}
      {passwords.map(x=><Card key={x.id}>
        <Paragraph fontSize={17} fontWeight="700">{x.name}</Paragraph>
        <Muted>{x.scopes.filter(s=>s!=="rest").map(s=>t(s==="imap"?"apScopeImap":"apScopeSmtp")).join(" · ")}</Muted>
        <Muted>{t("apCreated")+": "+when(x.createdAt)}</Muted>
        <Muted>{x.lastUsedAt?t("apLastUsed")+": "+when(x.lastUsedAt)+" ("+t(x.lastUsedProtocol==="smtp"?"apUsedSmtp":"apUsedImap")+")":t("apNeverUsed")}</Muted>
        {x.expiresAt&&!x.revokedAt&&<Muted>{Date.parse(x.expiresAt)<=Date.now()?t("apExpired"):t("apExpires")+": "+when(x.expiresAt)}</Muted>}
        {x.revokedAt?<Paragraph>{t("apRevoked")}</Paragraph>:<Actions>
          {revoking===x.id?<>
            <Paragraph width="100%">{t("apRevokeTell")}</Paragraph>
            <Action kind="danger" disabled={busy} onPress={()=>void perform(async()=>{await api.revokeAppPassword(x.id);await reload();},true)}>{t("apConfirmRevoke")}</Action>
            <Action kind="quiet" disabled={busy} onPress={()=>setRevoking(null)}>{t("cancel")}</Action>
          </>:<Action disabled={busy} label={t("apRevoke")+" "+x.name} onPress={()=>setRevoking(x.id)}>{t("apRevoke")}</Action>}
        </Actions>}
      </Card>)}
    </>}
  </YStack>;
}
