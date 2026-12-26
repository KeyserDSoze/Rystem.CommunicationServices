import React,{useState} from "react";
import {Paragraph,YStack} from "tamagui";
import * as api from "./api";
import {AppPasswords,ConnectionCard} from "./appPasswordUi";
import {Language,TextKey,translate} from "./i18n";
import {MailOff,useMailLoad} from "./mailUi";
import {Action,Muted,Subtitle} from "./ui";
import {Perform} from "./useAutoLoad";

/** What one mail user needs in a mail program: the settings, and a password for each device. */
export function AppPasswordPanel({language,dark,busy,perform,user,onClose}:{
  language:Language;dark:boolean;busy:boolean;perform:Perform;user:api.MailUser;onClose:()=>void;
}){
  const [passwords,setPasswords]=useState<api.AppPassword[]>([]);
  const [connection,setConnection]=useState<api.MailConnection|null>(null);
  const [addresses,setAddresses]=useState<string[]>([]);
  // The user is told about every app password in a mailbox of their own; without one there is none to issue.
  const [reachable,setReachable]=useState(false);
  const t=(key:TextKey)=>translate(language,key);
  const {state,reload}=useMailLoad(busy,perform,async()=>{
    const [list,settings,boxes]=await Promise.all([api.listAppPasswords(user.id),api.readMailConnection(),api.listMailboxes()]);
    setPasswords(list);setConnection(settings);
    setAddresses(boxes.filter(x=>x.ownerUserId===user.id&&x.enabled).map(x=>x.address));
    setReachable(boxes.some(x=>x.ownerUserId===user.id));
  });

  if(state==="off")return <MailOff language={language}/>;
  return <YStack gap="$3">
    <Action kind="quiet" disabled={busy} onPress={onClose}>{t("apBack")}</Action>
    <Subtitle>{user.displayName}</Subtitle>
    <Muted>{t("apIntro")}</Muted>
    {state==="ready"&&connection&&<>
      <ConnectionCard language={language} connection={connection} addresses={addresses}>
        {addresses.length===0&&<Paragraph>{t("apNoMailbox")}</Paragraph>}
      </ConnectionCard>
      <AppPasswords language={language} dark={dark} busy={busy} passwords={passwords} canCreate={reachable}
        notice={user.displayName+" "+t("apTell")} revokeTell={t("apRevokeTell")}
        onCreate={(name,scopes,days,shown)=>void perform(async()=>{
          shown(await api.createAppPassword(user.id,name,scopes,days));
          await reload();
        },true)}
        onRevoke={(id,done)=>void perform(async()=>{await api.revokeAppPassword(id);done();await reload();},true)}/>
    </>}
  </YStack>;
}
