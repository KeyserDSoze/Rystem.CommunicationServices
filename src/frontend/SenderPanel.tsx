import React,{useState} from "react";
import {TextInput} from "react-native";
import {Button,H2,Paragraph,YStack,XStack} from "tamagui";
import * as api from "./api";
import {CopyField} from "./CopyField";
import {Language,translate} from "./i18n";

export function SenderPanel({language,dark,busy,perform}:{
 language:Language;dark:boolean;busy:boolean;perform:(action:()=>Promise<void>,authenticated?:boolean)=>Promise<void>;
}) {
 const [items,setItems]=useState<api.Sender[]>([]);
 const [domains,setDomains]=useState<api.Domain[]>([]);
 const [loaded,setLoaded]=useState(false);
 const [selected,setSelected]=useState("");
 const [address,setAddress]=useState("");
 const [name,setName]=useState("");
 const [editing,setEditing]=useState("");
 const [draft,setDraft]=useState("");
 const t=(key:Parameters<typeof translate>[1])=>translate(language,key);
 const reload=async()=>{const [s,d]=await Promise.all([api.listSenders(),api.listDomains()]);
   setEditing("");setItems(s);setDomains(d);setSelected(old=>d.some(x=>x.id===old&&x.enabled&&x.verified)?old:"");setLoaded(true);};
 const action=(work:()=>Promise<void>)=>void perform(async()=>{await work();await reload();},true);
 const input=(label:string,value:string,onChange:(value:string)=>void,maxLength:number)=>
   <TextInput accessibilityLabel={label} value={value} onChangeText={onChange}
     autoCapitalize="none" autoCorrect={false} maxLength={maxLength}
     style={{minHeight:46,padding:12,borderWidth:1,borderRadius:8,borderColor:dark?"#64748b":"#94a3b8",color:dark?"#f8fafc":"#172033"}}/>;
 return <YStack gap="$3">
   <H2 size="$6">{t("senders")}</H2>
   <Button disabled={busy} onPress={()=>void perform(reload,true)}>{t("loadSenders")}</Button>
   {loaded&&<>
     <Paragraph>{t("selectDomain")}</Paragraph>
     {domains.filter(x=>x.enabled&&x.verified).map(x=><Button key={x.id} disabled={busy}
       variant={selected===x.id?undefined:"outlined"} onPress={()=>setSelected(x.id)}>{x.name}{selected===x.id?" ✓":""}</Button>)}
     <Paragraph>{t("senderAddress")}</Paragraph>
     {input(t("senderAddress"),address,setAddress,254)}
     <Paragraph>{t("displayName")}</Paragraph>
     <Paragraph>{t("displayNameHelp")}</Paragraph>
     {input(t("displayName"),name,setName,200)}
     <Button disabled={busy||!selected||!address.trim()} onPress={()=>action(async()=>{await api.createSender(selected,address.trim(),name);setAddress("");setName("");})}>{t("createSender")}</Button>
     {items.length===0&&<Paragraph>{t("noSenders")}</Paragraph>}
     {items.map(x=><YStack key={x.id} gap="$2">
       <XStack flexWrap="wrap" alignItems="center" justifyContent="space-between" gap="$2">
         <YStack><Paragraph>{x.address}</Paragraph><Paragraph>{x.displayName??t("noDisplayName")}</Paragraph><Paragraph>{t(x.enabled?"enabled":"disabled")}</Paragraph></YStack>
         <XStack flexWrap="wrap" gap="$2">
           <Button disabled={busy} onPress={()=>{setEditing(x.id);setDraft(x.displayName??"");}}>{t("editDisplayName")}</Button>
           <Button disabled={busy} onPress={()=>action(()=>api.enableSender(x.id,!x.enabled))}>{t(x.enabled?"disable":"enable")}</Button>
         </XStack>
       </XStack>
       <CopyField language={language} label={t("senderId")} value={x.id}/>
       {editing===x.id&&<YStack gap="$2">
         <Paragraph>{t("newDisplayName")}</Paragraph>
         {input(t("newDisplayName"),draft,setDraft,200)}
         <XStack flexWrap="wrap" gap="$2">
           <Button disabled={busy||!draft.trim()} onPress={()=>action(()=>api.renameSender(x.id,draft,x.profileVersion))}>{t("saveDisplayName")}</Button>
           {x.displayName!==null&&<Button disabled={busy} onPress={()=>action(()=>api.renameSender(x.id,null,x.profileVersion))}>{t("removeDisplayName")}</Button>}
           <Button disabled={busy} variant="outlined" onPress={()=>setEditing("")}>{t("cancel")}</Button>
         </XStack>
       </YStack>}
     </YStack>)}
     {items.length===50&&<Button disabled={busy} onPress={()=>void perform(async()=>{const next=await api.listSenders(items[49].id);setEditing("");setItems(next);},true)}>{t("nextPage")}</Button>}
   </>}
 </YStack>;
}
