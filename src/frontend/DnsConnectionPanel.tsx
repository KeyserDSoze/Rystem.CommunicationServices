import React,{useState} from "react";
import {Paragraph,XStack,YStack} from "tamagui";
import {AdminField} from "./AdminField";
import * as api from "./api";
import {Language,TextKey,translate} from "./i18n";
import {useAutoLoad,type Perform} from "./useAutoLoad";
import {Action,Actions,Card,Muted,Subtitle,useColors} from "./ui";

export const providerNames:Record<api.DnsProvider,string>={azure_dns:"Azure DNS",cloudflare:"Cloudflare",route53:"Amazon Route 53",
  google_cloud_dns:"Google Cloud DNS"};
const states:Record<api.DnsConnectionState,{text:TextKey;mark:string;tone:"good"|"warn"|"muted"}>={
  active:{text:"dnsConnectionActive",mark:"✓",tone:"good"},check_failed:{text:"dnsConnectionFailed",mark:"!",tone:"warn"},
  revoked:{text:"dnsConnectionRevoked",mark:"✕",tone:"muted"}};
const kinds:Record<api.DnsCredentialKind,TextKey>={managed_identity:"dnsManagedIdentity",service_principal:"dnsServicePrincipal",
  api_token:"dnsApiTokenKind",access_key:"dnsAccessKeyKind",service_account:"dnsServiceAccountKind"};
const refused:Record<api.DnsProvider,TextKey>={azure_dns:"dnsCheckUnauthorized",cloudflare:"dnsCloudflareRefused",route53:"dnsRoute53Refused",
  google_cloud_dns:"dnsGoogleRefused"};
const forget:Partial<Record<api.DnsProvider,TextKey>>={cloudflare:"dnsDeleteCloudflare",route53:"dnsDeleteRoute53",google_cloud_dns:"dnsDeleteGoogle"};
const uuid=/^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

type Field={key:keyof api.DnsSecrets;label:TextKey;replace:TextKey;maxLength:number;secret:boolean};
// What each kind of credential is made of.
const credentialFields:Record<api.DnsCredentialKind,Field[]>={
  managed_identity:[],
  service_principal:[{key:"clientSecret",label:"dnsClientSecret",replace:"dnsNewClientSecret",maxLength:512,secret:true}],
  api_token:[{key:"apiToken",label:"dnsApiToken",replace:"dnsNewApiToken",maxLength:256,secret:true}],
  access_key:[{key:"accessKeyId",label:"dnsAccessKeyId",replace:"dnsNewAccessKeyId",maxLength:128,secret:false},
    {key:"secretAccessKey",label:"dnsSecretAccessKey",replace:"dnsNewSecretAccessKey",maxLength:128,secret:true}],
  service_account:[{key:"serviceAccountKey",label:"dnsServiceAccountKey",replace:"dnsNewServiceAccountKey",maxLength:16000,secret:true}]};
const filled=(kind:api.DnsCredentialKind,values:api.DnsSecrets)=>credentialFields[kind].every(x=>!!values[x.key]?.trim());
const trimmed=(kind:api.DnsCredentialKind,values:api.DnsSecrets):api.DnsSecrets=>
  Object.fromEntries(credentialFields[kind].map(x=>[x.key,values[x.key]?.trim()]));

function CredentialFields({kind,values,onChange,replacing,language,dark,busy}:{
  kind:api.DnsCredentialKind;values:api.DnsSecrets;onChange:(values:api.DnsSecrets)=>void;replacing:boolean;language:Language;dark:boolean;busy:boolean;
}){
  return <>{credentialFields[kind].map(x=><AdminField key={x.key} label={translate(language,replacing?x.replace:x.label)} value={values[x.key]??""}
    onChange={value=>onChange({...values,[x.key]:value})} dark={dark} busy={busy} maxLength={x.maxLength} secret={x.secret}/>)}</>;
}

function ConnectionCard({item,language,dark,busy,perform,onChanged}:{
  item:api.DnsConnection;language:Language;dark:boolean;busy:boolean;perform:Perform;onChanged:()=>Promise<void>;
}){
  const [secrets,setSecrets]=useState<api.DnsSecrets|null>(null);
  const [revoking,setRevoking]=useState(false);
  const t=(key:TextKey)=>translate(language,key);
  const c=useColors();
  const state=states[item.status];
  const azure=item.provider==="azure_dns";
  const replace=t(azure?"dnsReplaceSecret":"dnsReplaceCredential");
  const failure=item.lastCheck==="unauthorized"?refused[item.provider]
    :item.lastCheck==="zone_not_found"?azure?"dnsCheckZoneMissing":"dnsZoneMismatch":"dnsCheckLater";
  const run=(work:()=>Promise<unknown>)=>void perform(async()=>{await work();await onChanged();},true);
  const save=()=>{
    const values=trimmed(item.credential,secrets??{});
    setSecrets(null);
    run(()=>api.replaceDnsSecret(item.id,values));
  };
  return <Card testID="dns-connection" gap="$2">
    <XStack flexWrap="wrap" justifyContent="space-between" alignItems="center" gap="$2">
      <Paragraph fontWeight="700" style={{wordBreak:"break-all"}}>{item.zoneName}</Paragraph>
      <Paragraph fontSize={14} fontWeight="700" color={c[state.tone] as never}>{state.mark} {t(state.text)}</Paragraph>
    </XStack>
    <Muted>{providerNames[item.provider]} · {t(kinds[item.credential])} · {t("dnsAllowedRecords")} {item.recordTypes.join(", ")}
      {item.checkedAt?" · "+t("dnsLastChecked")+" "+new Date(item.checkedAt).toLocaleString(language):""}</Muted>
    {item.status==="check_failed"&&<Paragraph fontSize={14} lineHeight={21}>{t(failure)}</Paragraph>}
    {item.status!=="revoked"&&<Actions>
      <Action disabled={busy} label={t("dnsCheckAccess")+": "+item.zoneName} onPress={()=>run(()=>api.checkDnsConnection(item.id))}>{t("dnsCheckAccess")}</Action>
      {item.credential!=="managed_identity"&&<Action kind="quiet" disabled={busy} expanded={secrets!==null} label={replace+": "+item.zoneName}
        onPress={()=>setSecrets(secrets===null?{}:null)}>{replace}</Action>}
      <Action kind="danger" disabled={busy} expanded={revoking} label={t("dnsRevoke")+": "+item.zoneName} onPress={()=>setRevoking(!revoking)}>{t("dnsRevoke")}</Action>
    </Actions>}
    {item.status!=="revoked"&&secrets!==null&&<YStack gap="$2">
      <CredentialFields kind={item.credential} values={secrets} onChange={setSecrets} replacing language={language} dark={dark} busy={busy}/>
      <Action kind="primary" disabled={busy||!filled(item.credential,secrets)} onPress={save}>{t(azure?"dnsSaveSecret":"dnsSaveCredential")}</Action>
    </YStack>}
    {item.status!=="revoked"&&revoking&&<YStack gap="$2">
      <Paragraph fontSize={14} lineHeight={21}>{t("dnsRevokeWarning")}{forget[item.provider]?" "+t(forget[item.provider]!):""}</Paragraph>
      <Action kind="danger" disabled={busy} onPress={()=>{setRevoking(false);run(()=>api.revokeDnsConnection(item.id));}}>{t("dnsConfirmRevoke")}</Action>
    </YStack>}
  </Card>;
}

function Steps({text}:{text:string}){
  return <YStack testID="dns-instructions" gap="$1.5">
    {text.split("\n").map((step,i)=><Paragraph key={i} fontSize={14} lineHeight={21}>{i+1}. {step}</Paragraph>)}
  </YStack>;
}

// The least the platform needs on one hosted zone, limited to the record types chosen.
function route53Policy(hostedZone:string,types:api.DnsWritableType[]){
  const Resource="arn:aws:route53:::hostedzone/"+(hostedZone||"YOUR_HOSTED_ZONE_ID");
  return JSON.stringify({Version:"2012-10-17",Statement:[
    {Effect:"Allow",Action:["route53:GetHostedZone","route53:ListResourceRecordSets"],Resource},
    {Effect:"Allow",Action:"route53:ChangeResourceRecordSets",Resource,
      Condition:{"ForAllValues:StringEquals":{"route53:ChangeResourceRecordSetsRecordTypes":types}}}]},null,2);
}

const emptyZone={resource:"",domain:"",zoneId:"",project:"",managed:""};

function ConnectionForm({view,language,dark,busy,perform,onChanged}:{
  view:api.DnsConnections;language:Language;dark:boolean;busy:boolean;perform:Perform;onChanged:()=>Promise<void>;
}){
  const [picked,setPicked]=useState<api.DnsProvider|null>(null);
  const [chosen,setChosen]=useState<api.DnsCredentialKind|null>(null);
  const [zone,setZone]=useState(emptyZone);
  const [directory,setDirectory]=useState("");
  const [application,setApplication]=useState("");
  const [secrets,setSecrets]=useState<api.DnsSecrets>({});
  const [types,setTypes]=useState<api.DnsWritableType[]>(["TXT","MX"]);
  const [accepted,setAccepted]=useState(false);
  const t=(key:TextKey)=>translate(language,key);
  const c=useColors();
  // Azure is offered only when one of its two ways of signing in is configured.
  const offered=view.providers.filter(x=>x!=="azure_dns"||view.managedIdentity||view.servicePrincipal);
  const provider=picked&&offered.includes(picked)?picked:offered[0];
  if(!provider)return null;
  const azure=provider==="azure_dns";
  const kind:api.DnsCredentialKind=provider==="cloudflare"?"api_token":provider==="route53"?"access_key":provider==="google_cloud_dns"?"service_account"
    :chosen??(view.managedIdentity?"managed_identity":"service_principal");
  const principal=kind==="service_principal";
  const set=(name:keyof typeof emptyZone,value:string)=>setZone({...zone,[name]:value});
  const domain=zone.domain.trim().toLowerCase().replace(/\.$/,"");
  const hostedZone=zone.zoneId.trim().replace(/^\/?hostedzone\//,"");
  const resource=azure?zone.resource.trim()
    :provider==="google_cloud_dns"?domain&&zone.project.trim()&&zone.managed.trim()?`google/${zone.project.trim()}/${zone.managed.trim()}/${domain}`:""
    :domain&&zone.zoneId.trim()?provider==="cloudflare"?`cloudflare/${zone.zoneId.trim().toLowerCase()}/${domain}`:`route53/${hostedZone}/${domain}`:"";
  const complete=!!resource&&types.length>0&&accepted&&filled(kind,secrets)&&
    (!principal||uuid.test(directory.trim())&&uuid.test(application.trim()));
  const choose=(next:api.DnsProvider)=>{
    // What was typed and accepted concerned another provider.
    setPicked(next);setZone(emptyZone);setSecrets({});setAccepted(false);
  };
  const toggle=(type:api.DnsWritableType)=>{
    // What was accepted named other record types.
    setAccepted(false);
    setTypes(api.dnsWritableTypes.filter(x=>x===type?!types.includes(x):types.includes(x)));
  };
  const submit=()=>{
    const input:api.NewDnsConnection={provider,credential:kind,zoneResourceId:resource,recordTypes:types,
      ...(principal?{directoryId:directory.trim(),applicationId:application.trim()}:{}),...trimmed(kind,secrets)};
    // The secret leaves the page's memory as soon as it is sent.
    setSecrets({});
    void perform(async()=>{
      await api.createDnsConnection(input);
      setZone(emptyZone);setDirectory("");setApplication("");setAccepted(false);setChosen(null);
      await onChanged();
    },true);
  };
  const field=(name:keyof typeof emptyZone,label:TextKey,maxLength:number)=>
    <AdminField label={t(label)} value={zone[name]} onChange={value=>set(name,value)} dark={dark} busy={busy} maxLength={maxLength}/>;
  const credential=<CredentialFields kind={kind} values={secrets} onChange={setSecrets} replacing={false} language={language} dark={dark} busy={busy}/>;
  return <Card>
    <Subtitle>{t("dnsAddConnection")}</Subtitle>
    <Paragraph fontSize={14} fontWeight="600">{t("dnsProviderQuestion")}</Paragraph>
    <Actions>
      {offered.map(x=><Action key={x} disabled={busy} pressed={x===provider} onPress={()=>choose(x)}>{providerNames[x]}</Action>)}
    </Actions>
    {azure?<>
      <Paragraph fontSize={14} fontWeight="600">{t("dnsHowToConnect")}</Paragraph>
      <Actions>
        {view.managedIdentity&&<Action disabled={busy} pressed={kind==="managed_identity"} onPress={()=>{setChosen("managed_identity");setSecrets({});}}>{t("dnsManagedIdentity")}</Action>}
        {view.servicePrincipal&&<Action disabled={busy} pressed={principal} onPress={()=>setChosen("service_principal")}>{t("dnsServicePrincipal")}</Action>}
      </Actions>
      <Muted>{t(principal?"dnsServicePrincipalHelp":"dnsManagedIdentityHelp")}</Muted>
      {field("resource","dnsZoneResource",500)}
      <Muted>{t("dnsZoneResourceHelp")}</Muted>
      {principal&&<>
        <AdminField label={t("dnsDirectoryId")} value={directory} onChange={setDirectory} dark={dark} busy={busy} maxLength={36}/>
        <AdminField label={t("dnsApplicationId")} value={application} onChange={setApplication} dark={dark} busy={busy} maxLength={36}/>
        {credential}
      </>}
    </>:<>
      <Steps text={t(provider==="cloudflare"?"dnsCloudflareSteps":provider==="route53"?"dnsRoute53Steps":"dnsGoogleSteps")}/>
      {field("domain","dnsZoneDomain",253)}
      <Muted>{t("dnsZoneDomainHelp")}</Muted>
      {provider==="cloudflare"&&field("zoneId","dnsZoneId",32)}
      {provider==="route53"&&<>
        {field("zoneId","dnsHostedZoneId",64)}
        <Paragraph fontSize={14} fontWeight="600">{t("dnsPolicyTitle")}</Paragraph>
        <Paragraph testID="dns-policy" fontSize={13} lineHeight={20} selectable color={c.muted as never}
          style={{whiteSpace:"pre-wrap",wordBreak:"break-all",fontFamily:"monospace"}}>{route53Policy(hostedZone,types)}</Paragraph>
      </>}
      {provider==="google_cloud_dns"&&<>
        {field("project","dnsProjectId",30)}
        {field("managed","dnsManagedZone",63)}
      </>}
      {credential}
    </>}
    <Paragraph fontSize={14} fontWeight="600">{t("dnsRecordTypes")}</Paragraph>
    <Actions>
      <Action disabled={busy} pressed={types.includes("TXT")} onPress={()=>toggle("TXT")}>{t("dnsTxtRecords")}</Action>
      <Action disabled={busy} pressed={types.includes("MX")} onPress={()=>toggle("MX")}>{t("dnsMxRecords")}</Action>
      <Action disabled={busy} pressed={types.includes("SRV")} onPress={()=>toggle("SRV")}>{t("dnsSrvRecords")}</Action>
    </Actions>
    {types.length>0&&<Action disabled={busy} pressed={accepted} onPress={()=>setAccepted(!accepted)}>
      {(accepted?"☑ ":"☐ ")+t("dnsConsent").replace("{types}",new Intl.ListFormat(language).format(types))}</Action>}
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
