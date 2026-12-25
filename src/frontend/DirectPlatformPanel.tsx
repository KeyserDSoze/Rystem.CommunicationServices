import React,{useState} from "react";
import {Paragraph,YStack} from "tamagui";
import {Action,Actions,Card,Muted,Subtitle,useColors} from "./ui";
import {AdminField} from "./AdminField";
import {CopyField} from "./CopyField";
import {useAutoLoad,Perform} from "./useAutoLoad";
import * as api from "./api";
import {Language,TextKey,translate} from "./i18n";

const needs:TextKey[]=["directNeedHost","directNeedAddress","directNeedPort","directNeedPtr","directNeedSpf","directNeedBounce"];
const checkNames:Record<api.PreflightCheck,TextKey>={outbound_port:"checkOutboundPort",egress_address:"checkEgressAddress",
  reverse_dns:"checkReverseDns",blocklist:"checkBlocklist",bounce_host:"checkBounceHost",spf:"checkSpf",keys:"checkKeys"};
// What each code of the delivery host means and what to do about it.
const codes:Record<string,TextKey>={greeted:"pfGreeted",port_blocked:"pfPortBlocked",no_probe_domain:"pfNoProbeDomain",
  dns_unavailable:"pfDnsUnavailable",address_confirmed:"pfAddressConfirmed",egress_differs:"pfEgressDiffers",egress_unknown:"pfEgressUnknown",
  static_not_confirmed:"pfStaticNotConfirmed",not_public:"pfNotPublic",matches:"pfMatches",ptr_missing:"pfPtrMissing",ptr_differs:"pfPtrDiffers",
  ehlo_differs:"pfEhloDiffers",not_listed:"pfNotListed",listed:"pfListed",blocklist_refused:"pfBlocklistRefused",
  blocklist_unavailable:"pfBlocklistUnavailable",accepted:"pfAccepted",bounce_host_missing:"pfBounceHostMissing",
  bounce_unreachable:"pfBounceUnreachable",bounce_refused:"pfBounceRefused",authorized:"pfAuthorized",spf_include_missing:"pfSpfIncludeMissing",
  no_spf_record:"pfNoSpfRecord",not_authorized:"pfNotAuthorized",spf_invalid:"pfSpfInvalid",signed:"pfSigned",no_key_yet:"pfNoKeyYet",
  cannot_sign:"pfCannotSign",check_failed:"pfCheckFailed"};
const limitNames:[keyof api.DirectLimits,TextKey][]=[["destinationSessions","directLimitDestinationSessions"],
  ["destinationPerMinute","directLimitDestinationMinute"],["addressSessions","directLimitAddressSessions"],
  ["tenantConcurrent","directLimitTenantConcurrent"],["tenantPerMinute","directLimitTenantMinute"]];

interface Form {bounceHost:string;spfInclude:string;returnPathLabel:string;probeDomains:string;blocklists:string;
  limits:Record<keyof api.DirectLimits,string>;warmupCaps:string}
const list=(value:string)=>value.split(",").map(x=>x.trim()).filter(Boolean);
const positive=(value:string)=>/^[1-9][0-9]{0,8}$/.test(value.trim());
const formOf=(x:api.DirectSettings):Form=>({bounceHost:x.bounceHost??"",spfInclude:x.spfInclude??"",returnPathLabel:x.returnPathLabel,
  probeDomains:x.probeDomains.join(", "),blocklists:x.blocklists.join(", "),warmupCaps:x.warmupCaps.join(", "),
  limits:Object.fromEntries(limitNames.map(([key])=>[key,String(x.limits[key])])) as Form["limits"]});
const inputOf=(x:api.DirectAddress):api.DirectAddressInput=>({id:x.id,publicAddress:x.publicAddress,localAddress:x.localAddress,
  ehloName:x.ehloName,enabled:x.enabled,paused:x.paused,staticConfirmed:x.staticConfirmed,warmup:x.warmupStartedOn!==null,
  expectedRevision:x.revision});
const newAddress:api.DirectAddressInput={publicAddress:"",localAddress:"",ehloName:"",enabled:true,paused:false,staticConfirmed:false,
  warmup:true,expectedRevision:0};

/** Platform administrator only: direct delivery, its sending addresses and what their checks found. */
export function DirectPlatformPanel({language,dark,busy,perform}:{language:Language;dark:boolean;busy:boolean;perform:Perform}){
  const [view,setView]=useState<api.DirectSettings|null>(null);
  const [form,setForm]=useState<Form|null>(null);
  const [edit,setEdit]=useState<api.DirectAddressInput|null>(null);
  const [limits,setLimits]=useState(false);
  const [notice,setNotice]=useState<TextKey|null>(null);
  const t=(key:TextKey)=>translate(language,key);
  const c=useColors();
  const when=(value:string)=>new Date(value).toLocaleString(language);
  // Only the settings form is filled again: what is being typed about an address stays.
  const show=(next:api.DirectSettings)=>{setView(next);setForm(formOf(next));};
  const load=async()=>{setNotice(null);setEdit(null);show(await api.readDirectSettings());};
  useAutoLoad(busy,perform,load);
  const change=(action:()=>Promise<api.DirectSettings>,done:TextKey|null=null)=>
    void perform(async()=>{setNotice(null);setView(await action());setNotice(done);},true);
  const set=(changes:Partial<Form>)=>{setNotice(null);setForm(current=>current&&{...current,...changes});};

  const valid=!!form&&!!form.returnPathLabel.trim()&&list(form.blocklists).length>0&&
    limitNames.every(([key])=>positive(form.limits[key]))&&list(form.warmupCaps).length>0&&list(form.warmupCaps).every(positive);
  const save=()=>{
    if(!view||!form)return;
    const input:api.DirectSettingsInput={bounceHost:form.bounceHost.trim()||null,spfInclude:form.spfInclude.trim()||null,
      returnPathLabel:form.returnPathLabel.trim(),probeDomains:list(form.probeDomains),blocklists:list(form.blocklists),
      limits:Object.fromEntries(limitNames.map(([key])=>[key,Number(form.limits[key])])) as unknown as api.DirectLimits,
      warmupCaps:list(form.warmupCaps).map(Number),expectedRevision:view.revision};
    void perform(async()=>{setNotice(null);show(await api.saveDirectSettings(input));setNotice("directSettingsSaved");},true);
  };
  const saveAddress=()=>{
    if(!edit)return;
    const input={...edit,publicAddress:edit.publicAddress.trim(),localAddress:edit.localAddress.trim(),ehloName:edit.ehloName.trim()};
    void perform(async()=>{setNotice(null);setView(await api.saveDirectAddress(input));setEdit(null);},true);
  };
  const spf=view?.addresses.filter(x=>x.enabled).map(x=>(x.publicAddress.includes(":")?"ip6:":"ip4:")+x.publicAddress)??[];
  const toggle=(label:TextKey,value:boolean,onPress:()=>void)=>
    <Action disabled={busy} pressed={value} onPress={onPress}>{t(label)+(value?" ✓":"")}</Action>;

  return <YStack testID="direct-delivery" gap="$3">
    <Subtitle>{t("directTitle")}</Subtitle>
    <Card>
      <Paragraph fontSize={14} lineHeight={21}>{t("directIntro")}</Paragraph>
      <Paragraph fontSize={14} fontWeight="700">{t("directNeedsTitle")}</Paragraph>
      <YStack gap="$1">{needs.map(key=><Paragraph key={key} fontSize={14} lineHeight={21}>• {t(key)}</Paragraph>)}</YStack>
    </Card>
    <Action disabled={busy} onPress={()=>void perform(load,true)}>{t("loadDirect")}</Action>
    {view&&form&&<>
      <Card>
        <Paragraph fontWeight="700">{t(view.enabled?"directOn":"directOff")}</Paragraph>
        {view.nodes.length?<Muted>{t("directHosts")} {view.nodes.map(x=>x.name+" ("+x.localAddresses.join(", ")+")").join("; ")}</Muted>
          :<Paragraph fontSize={14} color={c.warn as never}>{t("directNoHost")}</Paragraph>}
        <Action kind={view.enabled?"danger":"primary"} disabled={busy}
          onPress={()=>change(()=>api.enableDirect(!view.enabled,view.revision))}>{t(view.enabled?"directDisable":"directEnable")}</Action>
      </Card>
      <Card>
        <Paragraph fontWeight="700">{t("directSettingsTitle")}</Paragraph>
        <AdminField label={t("directBounceHost")} value={form.bounceHost} onChange={value=>set({bounceHost:value})} dark={dark} busy={busy} maxLength={253}/>
        <AdminField label={t("directSpfInclude")} value={form.spfInclude} onChange={value=>set({spfInclude:value})} dark={dark} busy={busy} maxLength={253}/>
        <AdminField label={t("directProbeDomains")} value={form.probeDomains} onChange={value=>set({probeDomains:value})} dark={dark} busy={busy} maxLength={1300}/>
        <Action kind="quiet" expanded={limits} onPress={()=>setLimits(!limits)}>{t(limits?"fewerDetails":"moreDetails")}</Action>
        {limits&&<YStack gap="$3">
          <AdminField label={t("directReturnLabel")} value={form.returnPathLabel} onChange={value=>set({returnPathLabel:value})} dark={dark} busy={busy} maxLength={63}/>
          <Muted>{t("directReturnLabelHelp")}</Muted>
          <AdminField label={t("directBlocklists")} value={form.blocklists} onChange={value=>set({blocklists:value})} dark={dark} busy={busy} maxLength={1300}/>
          <Paragraph fontSize={14} fontWeight="700">{t("directLimitsTitle")}</Paragraph>
          {limitNames.map(([key,label])=><AdminField key={key} label={t(label)} value={form.limits[key]}
            onChange={value=>set({limits:{...form.limits,[key]:value}})} dark={dark} busy={busy} maxLength={6} keyboardType="number-pad"/>)}
          <AdminField label={t("directWarmupCaps")} value={form.warmupCaps} onChange={value=>set({warmupCaps:value})} dark={dark} busy={busy} maxLength={1000}/>
          <Muted>{t("directWarmupHelp")}</Muted>
        </YStack>}
        <Action kind="primary" disabled={busy||!valid} onPress={save}>{t("directSaveSettings")}</Action>
        {notice==="directSettingsSaved"&&<Paragraph>{t(notice)}</Paragraph>}
      </Card>
      {spf.length>0&&<Card>
        <Paragraph fontWeight="700">{t("directSpfPublishTitle")}</Paragraph>
        {view.spfInclude?<>
          <Muted>{t("directSpfPublishHelp")}</Muted>
          <CopyField language={language} label={t("dnsFullName")} value={view.spfInclude} block/>
          <CopyField language={language} label={t("dnsType")} value="TXT" block/>
          <CopyField language={language} label={t("dnsValue")} value={"v=spf1 "+spf.join(" ")+" -all"} block/>
        </>:<Paragraph fontSize={14}>{t("directSpfNameMissing")}</Paragraph>}
      </Card>}
      <Subtitle>{t("directAddressesTitle")}</Subtitle>
      {view.addresses.length===0&&<Paragraph>{t("directNoAddresses")}</Paragraph>}
      {view.addresses.map(x=><Card key={x.id} testID={"direct-address-"+x.publicAddress} gap="$2">
        <Paragraph fontWeight="700" style={{wordBreak:"break-all"}}>{x.publicAddress}</Paragraph>
        <Paragraph fontSize={14} fontWeight="700" color={(x.usable&&x.enabled&&!x.paused?c.good:c.warn) as never}>
          {t(!x.enabled?"directDisabledAddress":x.paused?"directPausedAddress":x.usable?"directUsable":"directNotUsable")}</Paragraph>
        <Muted>{t("directLocalAddress")}: {x.localAddress} · EHLO: {x.ehloName}</Muted>
        <Muted>{x.warmupDay===null?"":t("directWarmupDay")+" "+x.warmupDay+" · "}{t("directSentToday")} {x.sentToday}</Muted>
        {x.checks.length===0&&<Muted>{t("directNotChecked")}</Muted>}
        {x.checks.map(check=><YStack key={check.node} gap="$1" paddingTop="$2" borderTopWidth={1} borderColor={c.border as never}>
          <Paragraph fontSize={13} fontWeight="700">{t("directChecksOn")} {check.node} · {when(check.checkedAt)}</Paragraph>
          {!check.current&&<Paragraph fontSize={14} color={c.warn as never}>{t("directOutdated")}</Paragraph>}
          {check.results.map(result=><Paragraph key={result.check} fontSize={14} lineHeight={21}>
            <Paragraph fontSize={14} fontWeight="700" color={(result.outcome==="passed"?c.good:result.outcome==="failed"?c.bad:c.warn) as never}>
              {result.outcome==="passed"?"✓":result.outcome==="failed"?"✕":"?"} {t(checkNames[result.check])}: </Paragraph>
            {codes[result.code]?t(codes[result.code]):result.code}
          </Paragraph>)}
        </YStack>)}
        <Actions>
          <Action disabled={busy} onPress={()=>setEdit(inputOf(x))}>{t("directEditAddress")}</Action>
          <Action disabled={busy} onPress={()=>change(()=>api.saveDirectAddress({...inputOf(x),paused:!x.paused}))}>{t(x.paused?"directResume":"directPause")}</Action>
          <Action disabled={busy} onPress={()=>change(()=>api.saveDirectAddress({...inputOf(x),enabled:!x.enabled}))}>{t(x.enabled?"directDisableAddress":"directEnableAddress")}</Action>
        </Actions>
      </Card>)}
      {edit?<Card>
        <Paragraph fontWeight="700">{t(edit.id?"directEditAddress":"directAddAddress")}</Paragraph>
        <AdminField label={t("directPublicAddress")} value={edit.publicAddress} onChange={publicAddress=>setEdit({...edit,publicAddress})} dark={dark} busy={busy} maxLength={45}/>
        <AdminField label={t("directLocalAddress")} value={edit.localAddress} onChange={localAddress=>setEdit({...edit,localAddress})} dark={dark} busy={busy} maxLength={45}/>
        <Muted>{t("directLocalHelp")}</Muted>
        <AdminField label={t("directEhlo")} value={edit.ehloName} onChange={ehloName=>setEdit({...edit,ehloName})} dark={dark} busy={busy} maxLength={253}/>
        <Muted>{t("directEhloHelp")}</Muted>
        {toggle("directStatic",edit.staticConfirmed,()=>setEdit({...edit,staticConfirmed:!edit.staticConfirmed}))}
        {toggle("directWarmup",edit.warmup,()=>setEdit({...edit,warmup:!edit.warmup}))}
        <Actions>
          <Action kind="primary" disabled={busy||!edit.publicAddress.trim()||!edit.localAddress.trim()||!edit.ehloName.trim()||!edit.staticConfirmed}
            onPress={saveAddress}>{t("directSaveAddress")}</Action>
          <Action disabled={busy} onPress={()=>setEdit(null)}>{t("directCancel")}</Action>
        </Actions>
      </Card>:<Action disabled={busy} onPress={()=>setEdit(newAddress)}>{t("directAddAddress")}</Action>}
      <Action disabled={busy} onPress={()=>change(api.requestPreflight,"directChecksRequested")}>{t("directRunChecks")}</Action>
      {notice==="directChecksRequested"&&<Paragraph>{t(notice)}</Paragraph>}
    </>}
  </YStack>;
}
