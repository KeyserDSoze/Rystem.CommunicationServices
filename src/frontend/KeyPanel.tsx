import React,{useState} from "react";
import {Button,H2,Paragraph,YStack,XStack} from "tamagui";
import * as api from "./api";
import {Language,translate} from "./i18n";

export function KeyPanel({language,busy,perform}:{
 language:Language;busy:boolean;perform:(action:()=>Promise<void>,authenticated?:boolean)=>Promise<void>;
}) {
 const [items,setItems]=useState<api.KeyMetadata[]>([]);
 const [loaded,setLoaded]=useState(false);
 const [confirm,setConfirm]=useState<string|null>(null);
 const t=(key:Parameters<typeof translate>[1])=>translate(language,key);
 const reload=async()=>{setConfirm(null);setItems(await api.listKeys());setLoaded(true);};
 return <YStack gap="$3">
   <H2 size="$6">{t("apiKeys")}</H2>
   <Button disabled={busy} onPress={()=>void perform(reload,true)}>{t("loadKeys")}</Button>
   {loaded&&items.length===0&&<Paragraph>{t("noKeys")}</Paragraph>}
   {items.map(x=><YStack key={x.id} borderWidth={1} borderColor="$borderColor" borderRadius="$4" padding="$3" gap="$2">
     <Paragraph fontWeight="600">{x.name}</Paragraph>
     <Paragraph>{t(x.revokedAt?"revoked":Date.parse(x.expiresAt)<=Date.now()?"expired":"activeKey")}</Paragraph>
     <Paragraph>{t("expires")}: {new Date(x.expiresAt).toLocaleString(language)}</Paragraph>
     {!x.revokedAt&&(confirm===x.id?<><Paragraph>{t("revokeWarning")}</Paragraph>
       <XStack flexWrap="wrap" gap="$2">
       <Button disabled={busy} onPress={()=>void perform(async()=>{setConfirm(null);await api.revokeKey(x.id);await reload();},true)}>{t("confirmRevoke")}</Button>
       <Button disabled={busy} onPress={()=>setConfirm(null)}>{t("cancel")}</Button>
       </XStack></>:<Button disabled={busy} onPress={()=>setConfirm(x.id)}>{t("revoke")}</Button>)}
   </YStack>)}
   {items.length===50&&<Button disabled={busy} onPress={()=>void perform(async()=>{setConfirm(null);setItems(await api.listKeys(items[49].id));},true)}>{t("nextPage")}</Button>}
 </YStack>;
}
