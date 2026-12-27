import React,{useState} from "react";
import {Paragraph,XStack,YStack} from "tamagui";
import {AdminField} from "./AdminField";
import * as api from "./api";
import {Language} from "./i18n";
import {useServices} from "./services";
import {Action,Actions,Card,Muted,Subtitle} from "./ui";
import {Perform,useAutoLoad} from "./useAutoLoad";

/** Services of the organization: added, renamed, archived and restored; never deleted. */
export function ServicePanel({language,dark,busy,perform}:{language:Language;dark:boolean;busy:boolean;perform:Perform}){
  const {t,list,reload}=useServices(language);
  const [name,setName]=useState("");
  const [editing,setEditing]=useState<{id:string;name:string}|null>(null);
  const [archiving,setArchiving]=useState("");
  const load=async()=>{setEditing(null);setArchiving("");await reload();};
  useAutoLoad(busy,perform,load);
  const change=(work:()=>Promise<void>)=>void perform(async()=>{await work();await load();},true);
  return <YStack gap="$3">
    <Muted>{t("svcIntro")}</Muted>
    <Action disabled={busy} onPress={()=>void perform(load,true)}>{t("loadServices")}</Action>
    <Card>
      <Subtitle>{t("svcAdd")}</Subtitle>
      <AdminField label={t("svcName")} value={name} onChange={setName} dark={dark} busy={busy} maxLength={80}/>
      <Action kind="primary" disabled={busy||!api.validServiceName(name)}
        onPress={()=>change(async()=>{await api.createService(name);setName("");})}>{t("svcCreate")}</Action>
    </Card>
    {list.map(x=><Card key={x.id} testID={"service-"+x.id} gap="$2">
      <XStack flexWrap="wrap" alignItems="center" justifyContent="space-between" gap="$2">
        <Paragraph fontSize={17} fontWeight="700" flexShrink={1} style={{wordBreak:"break-word"}}>{x.name}</Paragraph>
        {x.archived&&<Paragraph fontWeight="600">{t("svcArchivedState")}</Paragraph>}
      </XStack>
      <Muted>{[["svcDomains",x.domains],["svcSenders",x.senders],["svcKeys",x.apiKeys],["svcMailboxes",x.mailboxes]]
        .map(([label,count])=>t(label as "svcDomains")+": "+count).join(" · ")}</Muted>
      {x.isDefault&&<Muted>{t("svcFirst")}</Muted>}
      {editing?.id===x.id?<YStack gap="$2">
        <AdminField label={t("svcNewName")} value={editing.name} onChange={value=>setEditing({id:x.id,name:value})} dark={dark} busy={busy} maxLength={80}/>
        <Actions>
          <Action kind="primary" disabled={busy||!api.validServiceName(editing.name)}
            onPress={()=>change(()=>api.renameService(x.id,editing.name,x.version))}>{t("svcSaveName")}</Action>
          <Action kind="quiet" disabled={busy} onPress={()=>setEditing(null)}>{t("cancel")}</Action>
        </Actions>
      </YStack>:archiving===x.id?<YStack gap="$2">
        <Paragraph fontSize={14} lineHeight={21}>{t("svcArchiveWarning")}</Paragraph>
        {x.apiKeys>0&&<Paragraph fontSize={14} fontWeight="600">{t("svcArchiveKeys").replace("%n",String(x.apiKeys))}</Paragraph>}
        <Actions>
          <Action kind="danger" disabled={busy} onPress={()=>change(()=>api.archiveService(x.id,x.version))}>{t("svcConfirmArchive")}</Action>
          <Action kind="quiet" disabled={busy} onPress={()=>setArchiving("")}>{t("cancel")}</Action>
        </Actions>
      </YStack>:<Actions>
        <Action disabled={busy} onPress={()=>{setArchiving("");setEditing({id:x.id,name:x.name});}}>{t("svcRename")}</Action>
        {x.archived?<Action disabled={busy} onPress={()=>change(()=>api.restoreService(x.id,x.version))}>{t("svcRestore")}</Action>
          :!x.isDefault&&<Action kind="danger" disabled={busy} onPress={()=>{setEditing(null);setArchiving(x.id);}}>{t("svcArchive")}</Action>}
      </Actions>}
    </Card>)}
  </YStack>;
}
