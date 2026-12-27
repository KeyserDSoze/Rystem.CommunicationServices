import React,{useState} from "react";
import {AdminField} from "./AdminField";
import {Paragraph,YStack,XStack} from "tamagui";
import {Action,Actions,Card,Muted,Subtitle} from "./ui";
import {useAutoLoad} from "./useAutoLoad";
import * as api from "./api";
import {CopyField} from "./CopyField";
import {Language,translate} from "./i18n";
import {ServiceLabel,useServices} from "./services";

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
 const services=useServices(language);
 // A sender is of its domain's service, and an archived one takes no new sender.
 const offered=domains.filter(x=>x.enabled&&x.verified&&!services.of(x.serviceId)?.archived);
 const reload=async()=>{const [s,d]=await Promise.all([api.listSenders(undefined,services.filter),api.listDomains(services.filter)]);
   setEditing("");setItems(s);setDomains(d);setSelected(old=>d.some(x=>x.id===old&&x.enabled&&x.verified)?old:"");setLoaded(true);};
 const action=(work:()=>Promise<void>)=>void perform(async()=>{await work();await reload();},true);
 useAutoLoad(busy,perform,reload);
 return <YStack gap="$3">
   <Action disabled={busy} onPress={()=>void perform(reload,true)}>{t("loadSenders")}</Action>
   {loaded&&<>
     <Card>
       <Subtitle>{t("addSender")}</Subtitle>
       <Paragraph fontSize={14} fontWeight="600">{t("selectDomain")}</Paragraph>
       {services.current?.archived&&<Paragraph fontSize={14}>{t("svcArchivedNote")}</Paragraph>}
       <Actions>{offered.map(x=><Action key={x.id} disabled={busy}
         pressed={selected===x.id} onPress={()=>setSelected(x.id)}>{x.name}{services.suffix(x.serviceId)}{selected===x.id?" ✓":""}</Action>)}</Actions>
       <AdminField label={t("senderAddress")} value={address} onChange={setAddress} dark={dark} busy={busy} maxLength={254}/>
       <AdminField label={t("displayName")} value={name} onChange={setName} dark={dark} busy={busy} maxLength={200}/>
       <Muted>{t("displayNameHelp")}</Muted>
       <Action kind="primary" disabled={busy||!selected||!address.trim()} onPress={()=>action(async()=>{await api.createSender(selected,address.trim(),name);setAddress("");setName("");})}>{t("createSender")}</Action>
     </Card>
     {items.length===0&&<Paragraph>{t("noSenders")}</Paragraph>}
     {items.map(x=><Card key={x.id}>
       <XStack flexWrap="wrap" alignItems="center" justifyContent="space-between" gap="$2">
         <YStack flexShrink={1}><Paragraph fontWeight="700" style={{wordBreak:"break-all"}}>{x.address}</Paragraph><Paragraph fontSize={14}>{x.displayName??t("noDisplayName")}</Paragraph><Muted>{t(x.enabled?"enabled":"disabled")}</Muted><ServiceLabel language={language} id={x.serviceId}/></YStack>
         <XStack flexWrap="wrap" gap="$2">
           <Action disabled={busy} onPress={()=>{setEditing(x.id);setDraft(x.displayName??"");}}>{t("editDisplayName")}</Action>
           <Action disabled={busy} onPress={()=>action(()=>api.enableSender(x.id,!x.enabled))}>{t(x.enabled?"disable":"enable")}</Action>
         </XStack>
       </XStack>
       <CopyField language={language} label={t("senderId")} value={x.id}/>
       {editing===x.id&&<YStack gap="$2">
         <AdminField label={t("newDisplayName")} value={draft} onChange={setDraft} dark={dark} busy={busy} maxLength={200}/>
         <XStack flexWrap="wrap" gap="$2">
           <Action kind="primary" disabled={busy||!draft.trim()} onPress={()=>action(()=>api.renameSender(x.id,draft,x.profileVersion))}>{t("saveDisplayName")}</Action>
           {x.displayName!==null&&<Action disabled={busy} onPress={()=>action(()=>api.renameSender(x.id,null,x.profileVersion))}>{t("removeDisplayName")}</Action>}
           <Action kind="quiet" disabled={busy} onPress={()=>setEditing("")}>{t("cancel")}</Action>
         </XStack>
       </YStack>}
     </Card>)}
     {items.length===50&&<Action disabled={busy} onPress={()=>void perform(async()=>{const next=await api.listSenders(items[49].id,services.filter);setEditing("");setItems(next);},true)}>{t("nextPage")}</Action>}
   </>}
 </YStack>;
}
