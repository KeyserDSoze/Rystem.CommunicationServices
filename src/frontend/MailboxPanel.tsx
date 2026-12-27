import React,{useState} from "react";
import {Paragraph,YStack} from "tamagui";
import {AdminField} from "./AdminField";
import * as api from "./api";
import {Language,TextKey,translate} from "./i18n";
import {Choice,MailOff,fileSize,gibibyte,positive,useMailLoad} from "./mailUi";
import {MailboxView} from "./MailboxView";
import {Section} from "./PortalNavigation";
import {ServiceLabel,useServices} from "./services";
import {Action,Actions,Card,Muted,Subtitle} from "./ui";
import {Perform} from "./useAutoLoad";

export function MailboxPanel({language,dark,busy,perform,onSelect}:{
  language:Language;dark:boolean;busy:boolean;perform:Perform;onSelect:(section:Section)=>void;
}){
  const [boxes,setBoxes]=useState<api.Mailbox[]>([]);
  const [domains,setDomains]=useState<api.MailDomain[]>([]);
  const [users,setUsers]=useState<api.MailUser[]>([]);
  const [open,setOpen]=useState<api.MailboxDetail|null>(null);
  const [domainId,setDomainId]=useState<string|null>(null);
  const [localPart,setLocalPart]=useState("");
  const [displayName,setDisplayName]=useState("");
  const [kind,setKind]=useState<"user"|"shared"|null>(null);
  const [owner,setOwner]=useState<string|null>(null);
  const [size,setSize]=useState("");
  const [reserved,setReserved]=useState(false);
  const t=(key:TextKey)=>translate(language,key);
  const services=useServices(language);
  const {state,reload}=useMailLoad(busy,perform,async()=>{
    const list=await api.listMailboxes(services.filter);
    // A mailbox is of its domain's service, and an archived one takes no new mailbox.
    const verified=(await api.listMailDomains(services.filter)).domains.filter(x=>x.verified&&!services.of(x.serviceId)?.archived);
    setUsers(await api.listMailUsers());setBoxes(list);setDomains(verified);setOpen(null);
    setDomainId(current=>current??(verified.length===1?verified[0].domainId:null));
  });
  const domain=domains.find(x=>x.domainId===domainId);
  const bytes=size.trim()?positive(size):null;
  const ready=!!domain&&!!localPart.trim()&&!!displayName.trim()&&kind!==null&&(kind==="shared"||owner!==null)&&(!size.trim()||bytes!==null);
  const create=(reuseDeletedAddress:boolean)=>void perform(async()=>{
    setReserved(false);
    try{
      await api.createMailbox({domainId:domain!.domainId,localPart:localPart.trim(),kind:kind!,displayName:displayName.trim(),
        ownerUserId:kind==="user"?owner:null,quotaBytes:bytes===null?null:Math.round(bytes*gibibyte),reuseDeletedAddress});
    }catch(failure){
      if(failure instanceof api.ApiFailure&&failure.code==="mail_address_reserved")setReserved(true);
      throw failure;
    }
    setLocalPart("");setDisplayName("");setKind(null);setOwner(null);setSize("");
    await reload();
  },true);

  if(state==="off")return <MailOff language={language}/>;
  if(open)return <MailboxView key={open.mailbox.id} language={language} dark={dark} busy={busy} perform={perform} detail={open} users={users}
    onChanged={async()=>setOpen(await api.readMailbox(open.mailbox.id))} onClose={reload}/>;
  return <YStack gap="$3">
    <Muted>{t("mbIntro")}</Muted>
    <Action disabled={busy} onPress={()=>void perform(reload,true)}>{t("loadMailboxes")}</Action>
    {state==="ready"&&<>
      {services.current?.archived?<Paragraph>{t("svcArchivedNote")}</Paragraph>:domains.length===0?<Card><Paragraph>{t("mbNoDomain")}</Paragraph>
        <Action disabled={busy} onPress={()=>onSelect("domains")}>{t("openDomains")}</Action></Card>
      :<Card>
        <Subtitle>{t("addMailbox")}</Subtitle>
        <Paragraph fontSize={14} fontWeight="600">{t("mbDomain")}</Paragraph>
        <Actions>{domains.map(x=><Choice key={x.domainId} disabled={busy} chosen={domainId===x.domainId}
          onPress={()=>setDomainId(x.domainId)}>{x.name+services.suffix(x.serviceId)}</Choice>)}</Actions>
        <AdminField label={t("mbLocalPart")} value={localPart} onChange={value=>{setLocalPart(value);setReserved(false);}} dark={dark} busy={busy} maxLength={64}/>
        {domain&&!!localPart.trim()&&<Muted>{t("mbAddress")+" "+localPart.trim().toLowerCase()+"@"+domain.name}</Muted>}
        <AdminField label={t("mbName")} value={displayName} onChange={setDisplayName} dark={dark} busy={busy} maxLength={100}/>
        <Actions>
          <Choice disabled={busy} chosen={kind==="user"} onPress={()=>setKind("user")}>{t("mbPersonal")}</Choice>
          <Choice disabled={busy} chosen={kind==="shared"} onPress={()=>setKind("shared")}>{t("mbShared")}</Choice>
        </Actions>
        {kind==="user"&&(users.length===0
          ?<><Paragraph>{t("mbNoUsers")}</Paragraph><Action disabled={busy} onPress={()=>onSelect("mailUsers")}>{t("openMailUsers")}</Action></>
          :<><Paragraph fontSize={14} fontWeight="600">{t("mbOwner")}</Paragraph>
            <Actions>{users.filter(x=>x.enabled).map(x=><Choice key={x.id} disabled={busy} chosen={owner===x.id}
              onPress={()=>setOwner(x.id)}>{x.displayName}</Choice>)}</Actions></>)}
        <AdminField label={t("mbSize")} value={size} onChange={setSize} dark={dark} busy={busy} maxLength={7}/>
        <Action kind="primary" disabled={busy||!ready} onPress={()=>create(false)}>{t("createMailbox")}</Action>
        {reserved&&<Action disabled={busy||!ready} onPress={()=>create(true)}>{t("mbReuse")}</Action>}
      </Card>}
      {boxes.length===0&&<Paragraph>{t("noMailboxes")}</Paragraph>}
      {boxes.map(box=><Card key={box.id}>
        <Paragraph fontSize={17} fontWeight="700" style={{wordBreak:"break-all"}}>{box.address}</Paragraph>
        <Paragraph>{box.displayName} · {t(box.kind==="user"?"mbPersonal":"mbShared")} · {t(box.enabled?"mbAccepts":"mbRefuses")}{box.hold?" · "+t("mbHeld"):""}</Paragraph>
        <ServiceLabel language={language} id={box.serviceId}/>
        <Muted>{t("mbMessages")+" "+box.messages+" · "+t("mbUsed")+" "+fileSize(box.usedBytes,language)+" / "+fileSize(box.quotaBytes,language)}</Muted>
        <Action disabled={busy} label={t("openMailbox")+" "+box.address}
          onPress={()=>void perform(async()=>setOpen(await api.readMailbox(box.id)),true)}>{t("openMailbox")}</Action>
      </Card>)}
    </>}
  </YStack>;
}
