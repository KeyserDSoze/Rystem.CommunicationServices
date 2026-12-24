import React,{useState} from "react";
import {Paragraph,XStack,YStack} from "tamagui";
import {AdminField} from "./AdminField";
import * as api from "./api";
import {Language,TextKey,translate} from "./i18n";
import {useAutoLoad,type Perform} from "./useAutoLoad";
import {Action,Actions,Card,Muted,Subtitle,useColors} from "./ui";

async function organizations():Promise<api.OrganizationStatus[]>{
  const all:api.OrganizationStatus[]=[];
  for(let page=0;page<20;page++){
    const items=await api.listOrganizations(all.length?all[all.length-1].id:undefined);
    all.push(...items);
    if(items.length<50)break;
  }
  return all;
}

/** The zones organizations may manage with the platform's identity. Only the platform administrator sees it. */
export function DnsZoneGrantPanel({language,dark,busy,perform}:{language:Language;dark:boolean;busy:boolean;perform:Perform}){
  const [view,setView]=useState<api.DnsZoneGrants|null>(null);
  const [tenants,setTenants]=useState<api.OrganizationStatus[]>([]);
  const [chosen,setChosen]=useState<string|null>(null);
  const [resource,setResource]=useState("");
  const [withdrawing,setWithdrawing]=useState<string|null>(null);
  const t=(key:TextKey)=>translate(language,key);
  const c=useColors();
  const load=async()=>{
    const grants=await api.listZoneGrants();
    setView(grants);
    if(grants.managedIdentity)setTenants(await organizations());
  };
  useAutoLoad(busy,perform,load);
  const run=(work:()=>Promise<void>)=>void perform(async()=>{await work();await load();},true);
  const assign=()=>{
    if(!chosen)return;
    run(async()=>{await api.createZoneGrant(chosen,resource.trim());setResource("");setChosen(null);});
  };
  return <YStack gap="$3">
    <Muted>{t("zoneGrantsIntro")}</Muted>
    <Action disabled={busy} onPress={()=>void perform(load,true)}>{t("loadZoneGrants")}</Action>
    {view&&!view.managedIdentity&&<Paragraph>{t("zoneGrantsOff")}</Paragraph>}
    {view&&view.grants.length===0&&<Paragraph>{t("noZoneGrants")}</Paragraph>}
    {view?.grants.map(grant=><Card key={grant.id} testID="dns-zone-grant" gap="$2">
      <XStack flexWrap="wrap" justifyContent="space-between" alignItems="center" gap="$2">
        <Paragraph fontWeight="700" style={{wordBreak:"break-all"}}>{grant.zoneName} → {grant.organizationName}</Paragraph>
        <Paragraph fontSize={14} fontWeight="700" color={(grant.revokedAt?c.muted:c.good) as never}>
          {grant.revokedAt?"✕ "+t("zoneGrantWithdrawn"):"✓ "+t("zoneGrantActive")}</Paragraph>
      </XStack>
      <Muted>{grant.zoneResourceId}</Muted>
      {!grant.revokedAt&&<Action kind="danger" disabled={busy} expanded={withdrawing===grant.id} label={t("zoneGrantWithdraw")+": "+grant.zoneName}
        onPress={()=>setWithdrawing(withdrawing===grant.id?null:grant.id)}>{t("zoneGrantWithdraw")}</Action>}
      {!grant.revokedAt&&withdrawing===grant.id&&<YStack gap="$2">
        <Paragraph fontSize={14} lineHeight={21}>{t("zoneGrantWithdrawWarning")}</Paragraph>
        <Action kind="danger" disabled={busy} onPress={()=>{setWithdrawing(null);run(()=>api.revokeZoneGrant(grant.id));}}>{t("zoneGrantConfirm")}</Action>
      </YStack>}
    </Card>)}
    {view?.managedIdentity&&<Card>
      <Subtitle>{t("zoneGrantAdd")}</Subtitle>
      <AdminField label={t("dnsZoneResource")} value={resource} onChange={setResource} dark={dark} busy={busy} maxLength={500}/>
      <Muted>{t("dnsZoneResourceHelp")}</Muted>
      <Paragraph fontSize={14} fontWeight="600">{t("zoneGrantOrganization")}</Paragraph>
      <Actions>{tenants.map(tenant=><Action key={tenant.id} disabled={busy} pressed={chosen===tenant.id} onPress={()=>setChosen(tenant.id)}>{tenant.name}</Action>)}</Actions>
      <Action kind="primary" disabled={busy||!chosen||!resource.trim()} onPress={assign}>{t("zoneGrantAssign")}</Action>
    </Card>}
  </YStack>;
}
