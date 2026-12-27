import React,{useState} from "react";
import {Paragraph,YStack} from "tamagui";
import {AdminField} from "./AdminField";
import * as api from "./api";
import {Language,TextKey,translate} from "./i18n";
import {Choice,MailOff,useMailLoad} from "./mailUi";
import {ServiceLabel,together,useServices} from "./services";
import {Action,Actions,Card,Muted,Subtitle} from "./ui";
import {Perform} from "./useAutoLoad";

const toggled=(list:string[],id:string)=>list.includes(id)?list.filter(x=>x!==id):[...list,id];

export function AliasPanel({language,dark,busy,perform}:{language:Language;dark:boolean;busy:boolean;perform:Perform}){
  const [aliases,setAliases]=useState<api.MailAlias[]>([]);
  const [boxes,setBoxes]=useState<api.Mailbox[]>([]);
  const [domains,setDomains]=useState<api.MailDomain[]>([]);
  const [domainId,setDomainId]=useState<string|null>(null);
  const [localPart,setLocalPart]=useState("");
  const [targets,setTargets]=useState<string[]>([]);
  const [editing,setEditing]=useState<{id:string;targets:string[]}|null>(null);
  const [removing,setRemoving]=useState<string|null>(null);
  const [reserved,setReserved]=useState(false);
  const t=(key:TextKey)=>translate(language,key);
  const services=useServices(language);
  const {state,reload}=useMailLoad(busy,perform,async()=>{
    const list=await api.listAliases(services.filter);
    const verified=(await api.listMailDomains(services.filter)).domains.filter(x=>x.verified&&!services.of(x.serviceId)?.archived);
    setBoxes(await api.listMailboxes(services.filter));setAliases(list);setDomains(verified);setEditing(null);setRemoving(null);
    setDomainId(current=>current??(verified.length===1?verified[0].domainId:null));
  });
  const change=(work:()=>Promise<void>)=>void perform(async()=>{await work();await reload();},true);
  const domain=domains.find(x=>x.domainId===domainId);
  // Mail for an address goes only to mailboxes of its service.
  const usable=(of:api.Scoped|undefined)=>boxes.filter(x=>x.enabled&&together(x,of));
  const chosen=targets.filter(id=>usable(domain).some(x=>x.id===id));
  const ready=!!domain&&!!localPart.trim()&&chosen.length>0;
  const create=(reuseDeletedAddress:boolean)=>change(async()=>{
    setReserved(false);
    try{await api.createAlias({domainId:domain!.domainId,localPart:localPart.trim(),mailboxIds:chosen,reuseDeletedAddress});}
    catch(failure){
      if(failure instanceof api.ApiFailure&&failure.code==="mail_address_reserved")setReserved(true);
      throw failure;
    }
    setLocalPart("");setTargets([]);
  });
  const address=(id:string)=>boxes.find(x=>x.id===id)?.address??"—";
  const picker=(of:api.Scoped|undefined,selected:string[],select:(next:string[])=>void)=><Actions>{usable(of).map(x=><Choice key={x.id} disabled={busy}
    chosen={selected.includes(x.id)} onPress={()=>select(toggled(selected,x.id))}>{x.address}</Choice>)}</Actions>;

  if(state==="off")return <MailOff language={language}/>;
  return <YStack gap="$3">
    <Muted>{t("alIntro")}</Muted>
    <Action disabled={busy} onPress={()=>void perform(reload,true)}>{t("loadAliases")}</Action>
    {state==="ready"&&<>
      {services.current?.archived?<Paragraph>{t("svcArchivedNote")}</Paragraph>:domains.length===0||boxes.length===0?<Paragraph>{t("alNeedMailbox")}</Paragraph>:<Card testID="alias-form">
        <Subtitle>{t("addAlias")}</Subtitle>
        <Paragraph fontSize={14} fontWeight="600">{t("mbDomain")}</Paragraph>
        <Actions label={t("mbDomain")}>{domains.map(x=><Choice key={x.domainId} disabled={busy} chosen={domainId===x.domainId}
          onPress={()=>setDomainId(x.domainId)}>{x.name+services.suffix(x.serviceId)}</Choice>)}</Actions>
        <AdminField label={t("mbLocalPart")} value={localPart} onChange={value=>{setLocalPart(value);setReserved(false);}} dark={dark} busy={busy} maxLength={64}/>
        {domain&&!!localPart.trim()&&<Muted>{t("mbAddress")+" "+localPart.trim().toLowerCase()+"@"+domain.name}</Muted>}
        <Paragraph fontSize={14} fontWeight="600">{t("alTargets")}</Paragraph>
        {picker(domain,chosen,setTargets)}
        <Action kind="primary" disabled={busy||!ready} onPress={()=>create(false)}>{t("createAlias")}</Action>
        {reserved&&<Action disabled={busy||!ready} onPress={()=>create(true)}>{t("mbReuse")}</Action>}
      </Card>}
      {aliases.length===0&&<Paragraph>{t("noAliases")}</Paragraph>}
      {aliases.map(alias=><Card key={alias.id}>
        <Paragraph fontSize={17} fontWeight="700" style={{wordBreak:"break-all"}}>{alias.address}</Paragraph>
        <ServiceLabel language={language} id={alias.serviceId}/>
        <Paragraph>{t("alTargets")+": "+alias.mailboxIds.map(address).join(", ")} · {t(alias.enabled?"enabled":"disabled")}</Paragraph>
        {editing?.id===alias.id?<>
          {picker(alias,editing.targets,next=>setEditing({id:alias.id,targets:next}))}
          <Actions>
            <Action kind="primary" disabled={busy||!editing.targets.length} onPress={()=>change(()=>api.updateAlias(alias.id,alias.enabled,editing.targets))}>{t("saveAlias")}</Action>
            <Action kind="quiet" disabled={busy} onPress={()=>setEditing(null)}>{t("cancel")}</Action>
          </Actions>
        </>:<Actions>
          <Action disabled={busy} onPress={()=>setEditing({id:alias.id,targets:alias.mailboxIds})}>{t("alEdit")}</Action>
          <Action disabled={busy||!alias.mailboxIds.length} onPress={()=>change(()=>api.updateAlias(alias.id,!alias.enabled,alias.mailboxIds))}>{t(alias.enabled?"disable":"enable")}</Action>
          {removing===alias.id?<><Action kind="danger" disabled={busy} onPress={()=>change(()=>api.deleteAlias(alias.id))}>{t("confirmDeleteAlias")}</Action>
              <Action kind="quiet" disabled={busy} onPress={()=>setRemoving(null)}>{t("cancel")}</Action></>
            :<Action kind="danger" disabled={busy} onPress={()=>setRemoving(alias.id)}>{t("deleteAlias")}</Action>}
        </Actions>}
      </Card>)}
    </>}
  </YStack>;
}
