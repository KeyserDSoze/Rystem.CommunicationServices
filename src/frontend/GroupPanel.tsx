import React,{useState} from "react";
import {TextInput} from "react-native";
import {Button,H2,Paragraph,YStack,XStack} from "tamagui";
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
 return <YStack gap="$3">
   <H2 size="$6">{t("groups")}</H2>
   <Button disabled={busy} onPress={()=>void perform(reload,true)}>{t("loadGroups")}</Button>
   {loaded&&<>
     <TextInput accessibilityLabel={t("groupName")} value={name} onChangeText={setName}
       autoCapitalize="none" autoCorrect={false} maxLength={80}
       style={{minHeight:46,padding:12,borderWidth:1,borderRadius:8,borderColor:dark?"#64748b":"#94a3b8",color:dark?"#f8fafc":"#172033"}}/>
     <Button disabled={busy||!api.validAdminName(name)} onPress={()=>void perform(async()=>{await api.createGroup(name);setName("");await reload();},true)}>{t("createGroup")}</Button>
     <Paragraph>{t("groupSenderHelp")}</Paragraph>
     {senders.filter(s=>s.enabled).map(s=><Button key={s.id} disabled={busy} variant={selected===s.id?undefined:"outlined"} onPress={()=>setSelected(s.id)}>{s.address}{selected===s.id?" ✓":""}</Button>)}
     {senders.length===50&&<Button disabled={busy} onPress={()=>void perform(async()=>{setSenders(await api.listSenders(senders[49].id));setSelected("");},true)}>{t("nextSenders")}</Button>}
     {items.length===0&&<Paragraph>{t("noGroups")}</Paragraph>}
     {items.map(g=><YStack key={g.id} borderWidth={1} borderColor="$borderColor" borderRadius="$4" padding="$3" gap="$2">
       <Paragraph fontWeight="600">{g.name}</Paragraph>
       <CopyField language={language} label={t("groupId")} value={g.id}/>
       <Paragraph>{t(g.enabled?"enabled":"disabled")} · {t("groupMembers")}: {g.senderIds.length}</Paragraph>
       <Button disabled={busy} onPress={()=>mutate(()=>api.enableGroup(g.id,!g.enabled,g.version))}>{t(g.enabled?"disable":"enable")}</Button>
       {g.senderIds.map(id=><XStack key={id} flexWrap="wrap" alignItems="center" gap="$2">
         <Paragraph>{senders.find(s=>s.id===id)?.address??id}</Paragraph>
         <Button disabled={busy} onPress={()=>mutate(()=>api.setGroupMember(g.id,id,false,g.version))}>{t("removeMember")}</Button>
       </XStack>)}
       <Button disabled={busy||!chosen||!g.enabled||g.senderIds.length>=100||g.senderIds.includes(selected)}
         onPress={()=>mutate(()=>api.setGroupMember(g.id,selected,true,g.version))}>{t("addMember")}</Button>
     </YStack>)}
     {items.length===50&&<Button disabled={busy} onPress={()=>void perform(async()=>setItems(await api.listGroups(items[49].id)),true)}>{t("nextGroups")}</Button>}
   </>}
 </YStack>;
}
