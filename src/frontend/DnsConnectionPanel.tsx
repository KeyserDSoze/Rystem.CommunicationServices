import React,{useState} from "react";
import {Paragraph,XStack,YStack} from "tamagui";
import {AdminField} from "./AdminField";
import * as api from "./api";
import {Language,TextKey,translate} from "./i18n";
import {useAutoLoad,type Perform} from "./useAutoLoad";
import {Action,Actions,Card,Muted,Subtitle,useColors} from "./ui";

const states:Record<api.DnsConnectionState,{text:TextKey;mark:string;tone:"good"|"warn"|"muted"}>={
  active:{text:"dnsConnectionActive",mark:"✓",tone:"good"},check_failed:{text:"dnsConnectionFailed",mark:"!",tone:"warn"},
  revoked:{text:"dnsConnectionRevoked",mark:"✕",tone:"muted"}};
const failures:Partial<Record<api.DnsProviderCheck,TextKey>>={unauthorized:"dnsCheckUnauthorized",zone_not_found:"dnsCheckZoneMissing"};
const uuid=/^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

function ConnectionCard({item,language,dark,busy,perform,onChanged}:{
  item:api.DnsConnection;language:Language;dark:boolean;busy:boolean;perform:Perform;onChanged:()=>Promise<void>;
}){
  const [secret,setSecret]=useState<string|null>(null);
  const [revoking,setRevoking]=useState(false);
  const t=(key:TextKey)=>translate(language,key);
  const c=useColors();
  const state=states[item.status];
  const run=(work:()=>Promise<unknown>)=>void perform(async()=>{await work();await onChanged();},true);
  const save=()=>{
    const value=secret??"";
    setSecret(null);
    run(()=>api.replaceDnsSecret(item.id,value));
  };
  return <Card testID="dns-connection" gap="$2">
    <XStack flexWrap="wrap" justifyContent="space-between" alignItems="center" gap="$2">
      <Paragraph fontWeight="700" style={{wordBreak:"break-all"}}>{item.zoneName}</Paragraph>
      <Paragraph fontSize={14} fontWeight="700" color={c[state.tone] as never}>{state.mark} {t(state.text)}</Paragraph>
    </XStack>
    <Muted>{t(item.credential==="managed_identity"?"dnsManagedIdentity":"dnsServicePrincipal")} · {t("dnsAllowedRecords")} {item.recordTypes.join(", ")}
      {item.checkedAt?" · "+t("dnsLastChecked")+" "+new Date(item.checkedAt).toLocaleString(language):""}</Muted>
    {item.status==="check_failed"&&<Paragraph fontSize={14} lineHeight={21}>{t((item.lastCheck&&failures[item.lastCheck])||"dnsCheckLater")}</Paragraph>}
    {item.status!=="revoked"&&<Actions>
      <Action disabled={busy} label={t("dnsCheckAccess")+": "+item.zoneName} onPress={()=>run(()=>api.checkDnsConnection(item.id))}>{t("dnsCheckAccess")}</Action>
      {item.credential==="service_principal"&&<Action kind="quiet" disabled={busy} expanded={secret!==null} label={t("dnsReplaceSecret")+": "+item.zoneName}
        onPress={()=>setSecret(secret===null?"":null)}>{t("dnsReplaceSecret")}</Action>}
      <Action kind="danger" disabled={busy} expanded={revoking} label={t("dnsRevoke")+": "+item.zoneName} onPress={()=>setRevoking(!revoking)}>{t("dnsRevoke")}</Action>
    </Actions>}
    {item.status!=="revoked"&&secret!==null&&<YStack gap="$2">
      <AdminField label={t("dnsNewClientSecret")} value={secret} onChange={setSecret} dark={dark} busy={busy} maxLength={512} secret/>
      <Action kind="primary" disabled={busy||!secret.trim()} onPress={save}>{t("dnsSaveSecret")}</Action>
    </YStack>}
    {item.status!=="revoked"&&revoking&&<YStack gap="$2">
      <Paragraph fontSize={14} lineHeight={21}>{t("dnsRevokeWarning")}</Paragraph>
      <Action kind="danger" disabled={busy} onPress={()=>{setRevoking(false);run(()=>api.revokeDnsConnection(item.id));}}>{t("dnsConfirmRevoke")}</Action>
    </YStack>}
  </Card>;
}

function ConnectionForm({view,language,dark,busy,perform,onChanged}:{
  view:api.DnsConnections;language:Language;dark:boolean;busy:boolean;perform:Perform;onChanged:()=>Promise<void>;
}){
  const [chosen,setChosen]=useState<api.DnsCredentialKind|null>(null);
  const [resource,setResource]=useState("");
  const [directory,setDirectory]=useState("");
  const [application,setApplication]=useState("");
  const [secret,setSecret]=useState("");
  const [types,setTypes]=useState<api.DnsWritableType[]>(["TXT","MX"]);
  const [accepted,setAccepted]=useState(false);
  const t=(key:TextKey)=>translate(language,key);
  const kind=chosen??(view.managedIdentity?"managed_identity":view.servicePrincipal?"service_principal":null);
  const principal=kind==="service_principal";
  const complete=!!resource.trim()&&types.length>0&&accepted&&
    (!principal||uuid.test(directory.trim())&&uuid.test(application.trim())&&!!secret.trim());
  const toggle=(type:api.DnsWritableType)=>{
    // What was accepted named other record types.
    setAccepted(false);
    setTypes((["TXT","MX"] as const).filter(x=>x===type?!types.includes(x):types.includes(x)));
  };
  const submit=()=>{
    if(!kind)return;
    const input:api.NewDnsConnection={credential:kind,zoneResourceId:resource.trim(),recordTypes:types,
      ...(principal?{directoryId:directory.trim(),applicationId:application.trim(),clientSecret:secret.trim()}:{})};
    // The secret leaves the page's memory as soon as it is sent.
    setSecret("");
    void perform(async()=>{
      await api.createDnsConnection(input);
      setResource("");setDirectory("");setApplication("");setAccepted(false);setChosen(null);
      await onChanged();
    },true);
  };
  if(!kind)return null;
  return <Card>
    <Subtitle>{t("dnsAddConnection")}</Subtitle>
    <Paragraph fontSize={14} fontWeight="600">{t("dnsHowToConnect")}</Paragraph>
    <Actions>
      {view.managedIdentity&&<Action disabled={busy} pressed={kind==="managed_identity"} onPress={()=>{setChosen("managed_identity");setSecret("");}}>{t("dnsManagedIdentity")}</Action>}
      {view.servicePrincipal&&<Action disabled={busy} pressed={principal} onPress={()=>setChosen("service_principal")}>{t("dnsServicePrincipal")}</Action>}
    </Actions>
    <Muted>{t(principal?"dnsServicePrincipalHelp":"dnsManagedIdentityHelp")}</Muted>
    <AdminField label={t("dnsZoneResource")} value={resource} onChange={setResource} dark={dark} busy={busy} maxLength={500}/>
    <Muted>{t("dnsZoneResourceHelp")}</Muted>
    {principal&&<>
      <AdminField label={t("dnsDirectoryId")} value={directory} onChange={setDirectory} dark={dark} busy={busy} maxLength={36}/>
      <AdminField label={t("dnsApplicationId")} value={application} onChange={setApplication} dark={dark} busy={busy} maxLength={36}/>
      <AdminField label={t("dnsClientSecret")} value={secret} onChange={setSecret} dark={dark} busy={busy} maxLength={512} secret/>
    </>}
    <Paragraph fontSize={14} fontWeight="600">{t("dnsRecordTypes")}</Paragraph>
    <Actions>
      <Action disabled={busy} pressed={types.includes("TXT")} onPress={()=>toggle("TXT")}>{t("dnsTxtRecords")}</Action>
      <Action disabled={busy} pressed={types.includes("MX")} onPress={()=>toggle("MX")}>{t("dnsMxRecords")}</Action>
    </Actions>
    {types.length>0&&<Action disabled={busy} pressed={accepted} onPress={()=>setAccepted(!accepted)}>
      {(accepted?"☑ ":"☐ ")+t(types.length===2?"dnsConsentTxtMx":types[0]==="TXT"?"dnsConsentTxt":"dnsConsentMx")}</Action>}
    <Action kind="primary" disabled={busy||!complete} onPress={submit}>{t("dnsConnect")}</Action>
  </Card>;
}

/** The DNS zones the organization authorized. Secrets are only ever sent, never read back. */
export function DnsConnectionPanel({language,dark,busy,perform}:{language:Language;dark:boolean;busy:boolean;perform:Perform}){
  const [view,setView]=useState<api.DnsConnections|null>(null);
  const t=(key:TextKey)=>translate(language,key);
  const c=useColors();
  const load=async()=>setView(await api.listDnsConnections());
  useAutoLoad(busy,perform,load);
  return <YStack gap="$3">
    <Muted>{t("dnsConnectionsIntro")}</Muted>
    <Action disabled={busy} onPress={()=>void perform(load,true)}>{t("loadDnsConnections")}</Action>
    {view?.simulated&&<Card testID="dns-simulated" borderColor={c.warn as never} borderWidth={2}>
      <Paragraph fontWeight="700" color={c.warn as never}>{t("dnsSimulated")}</Paragraph></Card>}
    {view&&!view.enabled&&<Paragraph>{t("dnsConnectionsOff")}</Paragraph>}
    {view&&view.enabled&&view.connections.length===0&&<Paragraph>{t("noDnsConnections")}</Paragraph>}
    {view?.connections.map(item=><ConnectionCard key={item.id} item={item} language={language} dark={dark} busy={busy} perform={perform} onChanged={load}/>)}
    {view?.enabled&&view.consentVersion===api.dnsConsentVersion&&
      <ConnectionForm view={view} language={language} dark={dark} busy={busy} perform={perform} onChanged={load}/>}
  </YStack>;
}
