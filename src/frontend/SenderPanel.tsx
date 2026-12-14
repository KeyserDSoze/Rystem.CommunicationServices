import React,{useState} from "react";
import {TextInput} from "react-native";
import {Button,H2,Paragraph,YStack,XStack} from "tamagui";
import * as api from "./api";
import {Language,translate} from "./i18n";

export function SenderPanel({language,dark,busy,perform}:{
 language:Language;dark:boolean;busy:boolean;perform:(action:()=>Promise<void>,authenticated?:boolean)=>Promise<void>;
}) {
 const [items,setItems]=useState<api.Sender[]>([]);
 const [domains,setDomains]=useState<api.Domain[]>([]);
 const [loaded,setLoaded]=useState(false);
 const [selected,setSelected]=useState("");
 const [address,setAddress]=useState("");
 const t=(key:Parameters<typeof translate>[1])=>translate(language,key);
 const reload=async()=>{const [s,d]=await Promise.all([api.listSenders(),api.listDomains()]);
   setItems(s);setDomains(d);setSelected(old=>d.some(x=>x.id===old&&x.enabled&&x.verified)?old:"");setLoaded(true);};
 const action=(work:()=>Promise<void>)=>void perform(async()=>{await work();await reload();},true);
 return <YStack gap="$3">
   <H2 size="$6">{t("senders")}</H2>
   <Button disabled={busy} onPress={()=>void perform(reload,true)}>{t("loadSenders")}</Button>
   {loaded&&<>
     <Paragraph>{t("selectDomain")}</Paragraph>
     {domains.filter(x=>x.enabled&&x.verified).map(x=><Button key={x.id} disabled={busy}
       variant={selected===x.id?undefined:"outlined"} onPress={()=>setSelected(x.id)}>{x.name}{selected===x.id?" ✓":""}</Button>)}
     <Paragraph>{t("senderAddress")}</Paragraph>
     <TextInput accessibilityLabel={t("senderAddress")} value={address} onChangeText={setAddress}
       autoCapitalize="none" autoCorrect={false} maxLength={254}
       style={{minHeight:46,padding:12,borderWidth:1,borderRadius:8,borderColor:dark?"#64748b":"#94a3b8",color:dark?"#f8fafc":"#172033"}}/>
     <Button disabled={busy||!selected||!address.trim()} onPress={()=>action(async()=>{await api.createSender(selected,address.trim());setAddress("");})}>{t("createSender")}</Button>
     {items.length===0&&<Paragraph>{t("noSenders")}</Paragraph>}
     {items.map(x=><XStack key={x.id} flexWrap="wrap" alignItems="center" justifyContent="space-between" gap="$2">
       <YStack><Paragraph>{x.address}</Paragraph><Paragraph>{t(x.enabled?"enabled":"disabled")}</Paragraph></YStack>
       <Button disabled={busy} onPress={()=>action(()=>api.enableSender(x.id,!x.enabled))}>{t(x.enabled?"disable":"enable")}</Button>
     </XStack>)}
     {items.length===50&&<Button disabled={busy} onPress={()=>void perform(async()=>setItems(await api.listSenders(items[49].id)),true)}>{t("nextPage")}</Button>}
   </>}
 </YStack>;
}
