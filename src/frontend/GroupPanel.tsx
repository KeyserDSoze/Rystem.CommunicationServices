import React,{useState} from "react";
import {AdminField} from "./AdminField";
import {Paragraph,YStack,XStack} from "tamagui";
import {Action,Actions,Card,Muted,Subtitle} from "./ui";
import {useAutoLoad} from "./useAutoLoad";
import * as api from "./api";
import {CopyField} from "./CopyField";
import {Language,translate} from "./i18n";

export function GroupPanel({language,dark,busy,perform}:{
 language:Language;dark:boolean;busy:boolean;perform:(action:()=>Promise<void>,authenticated?:boolean)=>Promise<void>;
}) {
 const [items,setItems]=useState<api.SenderGroup[]>([]);
 const [senders,setSenders]=useState<api.Sender[]>([]);
 const [loaded,setLoaded]=useState(false);
 const [name,setName]=useState("");
 const [selected,setSelected]=useState("");
 const t=(key:Parameters<typeof translate>[1])=>translate(language,key);
 const reload=async()=>{const [g,s]=await Promise.all([api.listGroups(),api.listSenders()]);
   setItems(g);setSenders(s);setSelected("");setLoaded(true);};
 const mutate=(work:()=>Promise<api.SenderGroup>)=>void perform(async()=>{
   const result=await work();setItems(old=>old.map(x=>x.id===result.id?result:x));
 },true);
 const chosen=senders.find(s=>s.id===selected&&s.enabled);
 useAutoLoad(busy,perform,reload);
 return <YStack gap="$3">
   <Action disabled={busy} onPress={()=>void perform(reload,true)}>{t("loadGroups")}</Action>
   {loaded&&<>
     <Card>
       <Subtitle>{t("addGroup")}</Subtitle>
       <AdminField label={t("groupName")} value={name} onChange={setName} dark={dark} busy={busy} maxLength={80}/>
       <Action kind="primary" disabled={busy||!api.validAdminName(name)} onPress={()=>void perform(async()=>{await api.createGroup(name);setName("");await reload();},true)}>{t("createGroup")}</Action>
     </Card>
     <Muted>{t("groupSenderHelp")}</Muted>
     <Actions>{senders.filter(s=>s.enabled).map(s=><Action key={s.id} disabled={busy} pressed={selected===s.id} onPress={()=>setSelected(s.id)}>{s.address}{selected===s.id?" ✓":""}</Action>)}</Actions>
     {senders.length===50&&<Action disabled={busy} onPress={()=>void perform(async()=>{setSenders(await api.listSenders(senders[49].id));setSelected("");},true)}>{t("nextSenders")}</Action>}
     {items.length===0&&<Paragraph>{t("noGroups")}</Paragraph>}
     {items.map(g=><Card key={g.id}>
       <Paragraph fontSize={17} fontWeight="700">{g.name}</Paragraph>
       <CopyField language={language} label={t("groupId")} value={g.id}/>
       <Paragraph>{t(g.enabled?"enabled":"disabled")} · {t("groupMembers")}: {g.senderIds.length}</Paragraph>
       <Action disabled={busy} onPress={()=>mutate(()=>api.enableGroup(g.id,!g.enabled,g.version))}>{t(g.enabled?"disable":"enable")}</Action>
       {g.senderIds.map(id=><XStack key={id} flexWrap="wrap" alignItems="center" gap="$2">
         <Paragraph>{senders.find(s=>s.id===id)?.address??id}</Paragraph>
         <Action kind="quiet" disabled={busy} onPress={()=>mutate(()=>api.setGroupMember(g.id,id,false,g.version))}>{t("removeMember")}</Action>
       </XStack>)}
       <Action kind="primary" disabled={busy||!chosen||!g.enabled||g.senderIds.length>=100||g.senderIds.includes(selected)}
         onPress={()=>mutate(()=>api.setGroupMember(g.id,selected,true,g.version))}>{t("addMember")}</Action>
     </Card>)}
     {items.length===50&&<Action disabled={busy} onPress={()=>void perform(async()=>setItems(await api.listGroups(items[49].id)),true)}>{t("nextGroups")}</Action>}
   </>}
 </YStack>;
}
