import React,{useState} from "react";
import {Paragraph,YStack} from "tamagui";
import * as api from "./api";
import {CopyField} from "./CopyField";
import {Language,TextKey,translate} from "./i18n";
import {Choice,MailOff,useMailLoad} from "./mailUi";
import {ServiceLabel,together,useServices} from "./services";
import {Section} from "./PortalNavigation";
import {Action,Actions,Card,Muted,useColors} from "./ui";
import {Perform} from "./useAutoLoad";

const states:Record<api.MailDomainState,TextKey>={disabled:"mdStateOff",pending_mx:"mdStatePending",active:"mdStateActive"};

export function MailDomainPanel({language,busy,perform,onSelect}:{
  language:Language;dark:boolean;busy:boolean;perform:Perform;onSelect:(section:Section)=>void;
}){
  const [data,setData]=useState<{mxHost:string|null;domains:api.MailDomain[]}>({mxHost:null,domains:[]});
  const [boxes,setBoxes]=useState<api.Mailbox[]>([]);
  const [chosen,setChosen]=useState<Record<string,string>>({});
  const [confirm,setConfirm]=useState<string|null>(null);
  const [changing,setChanging]=useState<string|null>(null);
  const t=(key:TextKey)=>translate(language,key);
  const c=useColors();
  const services=useServices(language);
  const {state,reload}=useMailLoad(busy,perform,async()=>{
    const domains=await api.listMailDomains(services.filter);
    setData(domains);setBoxes(await api.listMailboxes(services.filter));setChosen({});setConfirm(null);setChanging(null);
  });
  const change=(work:()=>Promise<void>)=>void perform(async()=>{await work();await reload();},true);
  const address=(id:string|null)=>boxes.find(x=>x.id===id)?.address??"—";
  const usable=(domain:api.MailDomain)=>boxes.filter(x=>x.enabled&&together(x,domain));
  const choices=(domain:api.MailDomain)=><YStack gap="$2">
    <Paragraph fontSize={14} fontWeight="600">{t("mdPostmaster")}</Paragraph>
    <Actions>{usable(domain).map(box=><Choice key={box.id} disabled={busy} chosen={chosen[domain.domainId]===box.id}
      onPress={()=>setChosen(old=>({...old,[domain.domainId]:box.id}))}>{box.address}</Choice>)}</Actions>
  </YStack>;
  const enable=(domain:api.MailDomain,label:TextKey)=><Action kind="primary" disabled={busy||!chosen[domain.domainId]}
    onPress={()=>change(()=>api.enableMailDomain(domain.domainId,chosen[domain.domainId]))}>{t(label)}</Action>;

  if(state==="off")return <MailOff language={language}/>;
  return <YStack gap="$3">
    <Muted>{t("mdIntro")}</Muted>
    <Action disabled={busy} onPress={()=>void perform(reload,true)}>{t("loadMailDomains")}</Action>
    {state==="ready"&&<>
      {!data.mxHost&&<Paragraph>{t("mdNoHost")}</Paragraph>}
      {data.domains.length===0&&<><Paragraph>{t("mdNoDomains")}</Paragraph>
        <Action disabled={busy} onPress={()=>onSelect("domains")}>{t("openDomains")}</Action></>}
      {data.domains.map(domain=><Card key={domain.domainId} testID={"mail-domain-"+domain.name}>
        <Paragraph fontSize={17} fontWeight="700" style={{wordBreak:"break-all"}}>{domain.name}</Paragraph>
        <Paragraph fontWeight="700" color={(domain.state==="active"?c.good:domain.state==="pending_mx"?c.warn:c.muted) as never}>{t(states[domain.state])}</Paragraph>
        <ServiceLabel language={language} id={domain.serviceId}/>
        {!domain.verified&&<><Paragraph>{t("mdUnverified")}</Paragraph>
          <Action disabled={busy} onPress={()=>onSelect("domains")}>{t("openDomains")}</Action></>}
        {domain.state==="disabled"&&domain.verified&&(usable(domain).length===0
          ?<><Paragraph>{t("mdNeedMailbox")}</Paragraph><Action disabled={busy} onPress={()=>onSelect("mailboxes")}>{t("openMailboxes")}</Action></>
          :<>{choices(domain)}
            <Paragraph fontSize={14} lineHeight={21}>{t("mdWarning")}</Paragraph>
            {data.mxHost&&enable(domain,"mdEnable")}
          </>)}
        {domain.state==="pending_mx"&&data.mxHost&&<>
          <Paragraph fontSize={14} lineHeight={21}>{t("mdPublish")}</Paragraph>
          <CopyField language={language} label={t("dnsType")} value="MX" block/>
          <CopyField language={language} label={t("dnsName")} value="@" block/>
          <CopyField language={language} label={t("dnsPriority")} value="10" block/>
          <CopyField language={language} label={t("mdHost")} value={data.mxHost} block/>
          <Muted>{t("mdOrLet")}</Muted>
          <Action kind="quiet" disabled={busy} onPress={()=>onSelect("domains")}>{t("openDomains")}</Action>
          <Action kind="primary" disabled={busy} onPress={()=>change(()=>api.checkMailDomain(domain.domainId))}>{t("mdCheck")}</Action>
        </>}
        {domain.state==="active"&&<>
          <Paragraph>{t("mdActive")}</Paragraph>
          <Paragraph fontSize={14} fontWeight="600">{t("mdCatchAll")}</Paragraph>
          <Actions>
            <Choice disabled={busy} chosen={!domain.catchAllMailboxId}
              onPress={()=>change(()=>api.setCatchAll(domain.domainId,null))}>{t("mdCatchAllRefuse")}</Choice>
            {usable(domain).map(box=><Choice key={box.id} disabled={busy} chosen={domain.catchAllMailboxId===box.id}
              onPress={()=>change(()=>api.setCatchAll(domain.domainId,box.id))}>{box.address}</Choice>)}
          </Actions>
          <Muted>{t("mdCatchAllNote")}</Muted>
        </>}
        {domain.state!=="disabled"&&<>
          <Muted>{t("mdReportsTo")+" "+address(domain.postmasterMailboxId)}</Muted>
          {changing===domain.domainId?<>{choices(domain)}{enable(domain,"mdSavePostmaster")}</>
            :<Action kind="quiet" disabled={busy} onPress={()=>setChanging(domain.domainId)}>{t("mdChangePostmaster")}</Action>}
          {domain.mxCheckedAt&&<Muted>{t("dnsLastChecked")+" "+new Date(domain.mxCheckedAt).toLocaleString(language)}</Muted>}
          {confirm===domain.domainId?<><Paragraph>{t("mdDisableWarning")}</Paragraph><Actions>
              <Action kind="danger" disabled={busy} onPress={()=>change(()=>api.disableMailDomain(domain.domainId))}>{t("mdConfirmDisable")}</Action>
              <Action kind="quiet" disabled={busy} onPress={()=>setConfirm(null)}>{t("cancel")}</Action></Actions></>
            :<Action kind="quiet" disabled={busy} onPress={()=>setConfirm(domain.domainId)}>{t("mdDisable")}</Action>}
        </>}
      </Card>)}
    </>}
  </YStack>;
}
