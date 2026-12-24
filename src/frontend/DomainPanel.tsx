import React, { useState } from "react";
import { TextInput } from "react-native";
import { Button, H2, Paragraph, YStack, XStack } from "tamagui";
import {DkimPanel} from "./DkimPanel";
import {DomainDiagnosticsPanel} from "./DomainDiagnosticsPanel";
import {DomainSetupPanel} from "./DomainSetupPanel";
import type {Section} from "./PortalNavigation";
import * as api from "./api";
import {CopyField} from "./CopyField";
import { Language, translate } from "./i18n";

export function DomainPanel({language,dark,busy,perform,onSelect}:{
  language:Language; dark:boolean; busy:boolean;
  perform:(action:()=>Promise<void>,authenticated?:boolean)=>Promise<void>;
  onSelect:(section:Section)=>void;
}) {
  const [items,setItems]=useState<api.Domain[]>([]);
  const [loaded,setLoaded]=useState(false);
  const [name,setName]=useState("");
  const [revision,setRevision]=useState(0);
  const [setup,setSetup]=useState<string|null>(null);
  const t=(key:Parameters<typeof translate>[1])=>translate(language,key);
  const reload=async()=>{setRevision(v=>v+1);setItems(await api.listDomains());setLoaded(true);};
  const action=(work:()=>Promise<void>)=>void perform(async()=>{await work();await reload();},true);
  const configured=items.find(item=>item.id===setup);
  if(configured)return <DomainSetupPanel key={configured.id} domain={configured} language={language} dark={dark} busy={busy}
    perform={perform} onSelect={onSelect} onBack={()=>{setSetup(null);action(async()=>{});}}/>;
  return <YStack gap="$3">
    <H2 size="$6">{t("domains")}</H2>
    <Button disabled={busy} onPress={()=>void perform(reload,true)}>{t("loadDomains")}</Button>
    <Paragraph>{t("domainName")}</Paragraph>
    <TextInput accessibilityLabel={t("domainName")} value={name} onChangeText={setName}
      autoCapitalize="none" autoCorrect={false} maxLength={253}
      style={{minHeight:46,padding:12,borderWidth:1,borderRadius:8,
        borderColor:dark?"#64748b":"#94a3b8",color:dark?"#f8fafc":"#172033"}}/>
    <Button disabled={busy||!name.trim()} onPress={()=>action(async()=>{await api.registerDomain(name.trim());setName("");})}>{t("registerDomain")}</Button>
    {loaded&&items.length===0&&<Paragraph>{t("noDomains")}</Paragraph>}
    {items.map(item=><YStack key={item.id} borderWidth={1} borderColor="$borderColor" borderRadius="$4" padding="$3" gap="$2">
      <Paragraph fontWeight="600">{item.name}</Paragraph>
      <Paragraph>{t(item.verified?"verified":"notVerified")} · {t(item.enabled?"enabled":"disabled")}</Paragraph>
      <Button themeInverse disabled={busy} onPress={()=>setSetup(item.id)}>{t("setupOpen")}</Button>
      {item.verifiedUntil&&<Paragraph>{t(Date.parse(item.verifiedUntil)>Date.now()?"proofUntil":"proofExpired")}: {new Date(item.verifiedUntil).toLocaleString(language)}</Paragraph>}
      <CopyField language={language} label={t("domainId")} value={item.id}/>
      <Paragraph>{t("txtHelp")}</Paragraph>
      <CopyField language={language} label={t("txtRecordName")} value={item.txtName}/>
      <CopyField language={language} label={t("txtRecordValue")} value={item.txtValue}/>
      <XStack flexWrap="wrap" gap="$2">
        <Button disabled={busy||!item.enabled} onPress={()=>action(()=>api.verifyDomain(item.id))}>{t("verifyDomain")}</Button>
        <Button disabled={busy} onPress={()=>action(()=>api.enableDomain(item.id,!item.enabled))}>{t(item.enabled?"disable":"enable")}</Button>
      </XStack>
      <DomainDiagnosticsPanel key={"diagnostics-"+item.id+"-"+revision} domain={item} language={language} busy={busy} perform={perform}/>
      <DkimPanel key={"dkim-"+item.id+"-"+revision} domain={item} language={language} busy={busy} perform={perform}/>
    </YStack>)}
  </YStack>;
}
