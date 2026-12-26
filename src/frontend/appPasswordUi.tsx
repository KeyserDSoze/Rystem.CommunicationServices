import React,{useState} from "react";
import {Paragraph,YStack} from "tamagui";
import {AdminField} from "./AdminField";
import * as api from "./api";
import {CopyField} from "./CopyField";
import {Language,TextKey,translate} from "./i18n";
import {Choice} from "./mailUi";
import {Action,Actions,Card,Muted,Subtitle} from "./ui";

const lifetimes=[[null,"apNoExpiry"],[90,"apDays90"],[365,"apYear"]] as const;

/** The settings a mail program needs, as the administrator and the mail user both read them. */
export function ConnectionCard({language,connection,addresses,children}:{
  language:Language;connection:api.MailConnection;addresses:string[];children?:React.ReactNode;
}){
  const t=(key:TextKey)=>translate(language,key);
  const server=(label:TextKey,host:string,port:TextKey)=><YStack gap="$1">
    <CopyField language={language} label={t(label)} value={host}/>
    <Muted>{t(port)}</Muted>
  </YStack>;
  return <Card testID="mail-connection">
    <Subtitle>{t("apConnectTitle")}</Subtitle>
    {children}
    {!connection.imap&&!connection.submission?<Paragraph>{t("apNotSet")}</Paragraph>:<>
      <Paragraph>{t("apSteps")}</Paragraph>
      {addresses.map(address=><CopyField key={address} language={language} label={t("apAddress")} value={address}/>)}
      {connection.imap&&server("apIncoming",connection.imap.host,"apIncomingPort")}
      {connection.submission?server("apOutgoing",connection.submission.host,"apOutgoingPort"):<Paragraph>{t("apNoOutgoing")}</Paragraph>}
      <Paragraph>{t("apPasswordNote")}</Paragraph>
    </>}
  </Card>;
}

/** The app passwords of one user: a new one, shown once, and the ones there are. */
export function AppPasswords({language,dark,busy,passwords,notice,revokeTell,canCreate,onCreate,onRevoke}:{
  language:Language;dark:boolean;busy:boolean;passwords:api.AppPassword[];
  /** What happens when one is created, and when one is revoked. */ notice:string;revokeTell:string;canCreate:boolean;
  onCreate:(name:string,scopes:api.MailScope[],days:number|null,shown:(secret:string)=>void)=>void;
  onRevoke:(id:string,done:()=>void)=>void;
}){
  const [name,setName]=useState("");
  const [scopes,setScopes]=useState<api.MailScope[]>(["imap","smtp"]);
  const [days,setDays]=useState<number|null>(null);
  const [secret,setSecret]=useState<string|null>(null);
  const [revoking,setRevoking]=useState<string|null>(null);
  const t=(key:TextKey)=>translate(language,key);
  const when=(value:string)=>new Date(value).toLocaleString(language);
  const toggle=(scope:api.MailScope)=>setScopes(old=>old.includes(scope)?old.filter(x=>x!==scope):[...old,scope]);
  const create=()=>onCreate(name.trim(),(["imap","smtp"] as const).filter(x=>scopes.includes(x)),days,password=>{
    setSecret(password);setName("");setScopes(["imap","smtp"]);setDays(null);
  });

  return <YStack gap="$3">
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
      <Paragraph testID="app-password-notice">{notice}</Paragraph>
      <Action kind="primary" disabled={busy||!canCreate||!name.trim()||scopes.length===0} onPress={create}>{t("apCreate")}</Action>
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
          <Paragraph width="100%">{revokeTell}</Paragraph>
          <Action kind="danger" disabled={busy} onPress={()=>onRevoke(x.id,()=>setRevoking(null))}>{t("apConfirmRevoke")}</Action>
          <Action kind="quiet" disabled={busy} onPress={()=>setRevoking(null)}>{t("cancel")}</Action>
        </>:<Action disabled={busy} label={t("apRevoke")+" "+x.name} onPress={()=>setRevoking(x.id)}>{t("apRevoke")}</Action>}
      </Actions>}
    </Card>)}
  </YStack>;
}
