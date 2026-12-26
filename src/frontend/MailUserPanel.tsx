import React,{useState} from "react";
import {Paragraph,YStack} from "tamagui";
import {AdminField} from "./AdminField";
import * as api from "./api";
import {AppPasswordPanel} from "./AppPasswordPanel";
import {Language,TextKey,translate} from "./i18n";
import {IdentityProviderPanel,UserSignInPanel} from "./MailIdentityPanel";
import {MailOff,useMailLoad} from "./mailUi";
import {Action,Actions,Card,Muted,Subtitle} from "./ui";
import {Perform} from "./useAutoLoad";

export function MailUserPanel({language,dark,busy,perform}:{language:Language;dark:boolean;busy:boolean;perform:Perform}){
  const [users,setUsers]=useState<api.MailUser[]>([]);
  const [login,setLogin]=useState("");
  const [name,setName]=useState("");
  const [renaming,setRenaming]=useState<{id:string;name:string}|null>(null);
  const [programs,setPrograms]=useState<api.MailUser|null>(null);
  const [signIn,setSignIn]=useState<api.MailUser|null>(null);
  const [providers,setProviders]=useState(false);
  const t=(key:TextKey)=>translate(language,key);
  const {state,reload}=useMailLoad(busy,perform,async()=>{setUsers(await api.listMailUsers());setRenaming(null);});
  const change=(work:()=>Promise<void>)=>void perform(async()=>{await work();await reload();},true);

  if(state==="off")return <MailOff language={language}/>;
  if(programs)return <AppPasswordPanel key={programs.id} language={language} dark={dark} busy={busy} perform={perform} user={programs} onClose={()=>setPrograms(null)}/>;
  if(signIn)return <UserSignInPanel key={signIn.id} language={language} dark={dark} busy={busy} perform={perform} user={signIn} onClose={()=>setSignIn(null)}/>;
  if(providers)return <IdentityProviderPanel language={language} dark={dark} busy={busy} perform={perform} onClose={()=>setProviders(false)}/>;
  return <YStack gap="$3">
    <Muted>{t("muIntro")}</Muted>
    <Actions>
      <Action disabled={busy} onPress={()=>void perform(reload,true)}>{t("loadMailUsers")}</Action>
      <Action disabled={busy} onPress={()=>setProviders(true)}>{t("idTitle")}</Action>
    </Actions>
    {state==="ready"&&<>
      <Card>
        <Subtitle>{t("addMailUser")}</Subtitle>
        <AdminField label={t("muLogin")} value={login} onChange={setLogin} dark={dark} busy={busy} maxLength={128}/>
        <AdminField label={t("muName")} value={name} onChange={setName} dark={dark} busy={busy} maxLength={100}/>
        <Action kind="primary" disabled={busy||!login.trim()||!name.trim()}
          onPress={()=>change(async()=>{await api.createMailUser(login.trim(),name.trim());setLogin("");setName("");})}>{t("createMailUser")}</Action>
      </Card>
      {users.length===0&&<Paragraph>{t("noMailUsers")}</Paragraph>}
      {users.map(user=><Card key={user.id}>
        <Paragraph fontSize={17} fontWeight="700">{user.displayName}</Paragraph>
        <Muted>{user.login+" · "+t(user.enabled?"enabled":"disabled")}</Muted>
        {renaming?.id===user.id?<>
          <AdminField label={t("muName")+": "+user.login} value={renaming.name} onChange={value=>setRenaming({id:user.id,name:value})} dark={dark} busy={busy} maxLength={100}/>
          <Actions>
            <Action kind="primary" disabled={busy||!renaming.name.trim()} onPress={()=>change(()=>api.updateMailUser(user.id,renaming.name.trim(),user.enabled))}>{t("saveDisplayName")}</Action>
            <Action kind="quiet" disabled={busy} onPress={()=>setRenaming(null)}>{t("cancel")}</Action>
          </Actions>
        </>:<Actions>
          <Action disabled={busy} onPress={()=>setPrograms(user)}>{t("apOpen")}</Action>
          <Action disabled={busy} label={t("idSignInOf")+" "+user.displayName} onPress={()=>setSignIn(user)}>{t("idSignIn")}</Action>
          <Action disabled={busy} onPress={()=>setRenaming({id:user.id,name:user.displayName})}>{t("editDisplayName")}</Action>
          <Action disabled={busy} onPress={()=>change(()=>api.updateMailUser(user.id,user.displayName,!user.enabled))}>{t(user.enabled?"disable":"enable")}</Action>
        </Actions>}
      </Card>)}
    </>}
  </YStack>;
}
