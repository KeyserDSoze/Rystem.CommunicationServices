import React,{useState} from "react";
import {Paragraph,YStack} from "tamagui";
import {AdminField} from "./AdminField";
import * as api from "./api";
import {Language,TextKey,translate} from "./i18n";
import {Choice,fileSize,gibibyte,positive,whole} from "./mailUi";
import {Action,Actions,Card,Muted,Subtitle} from "./ui";
import {Perform} from "./useAutoLoad";

const folderNames:Record<api.MailboxDetail["folders"][number]["folder"],TextKey>={inbox:"folderInbox",drafts:"folderDrafts",sent:"folderSent",
  trash:"folderTrash",junk:"folderJunk",archive:"folderArchive","":"folderOther"};
const asGigabytes=(bytes:number)=>String(Math.round(bytes/gibibyte*100)/100);

/** One mailbox: counts and settings. Content, subjects and senders never reach the portal. */
export function MailboxView({language,dark,busy,perform,detail,users,onChanged,onClose}:{
  language:Language;dark:boolean;busy:boolean;perform:Perform;detail:api.MailboxDetail;users:api.MailUser[];
  onChanged:()=>Promise<void>;onClose:()=>Promise<void>;
}){
  const box=detail.mailbox;
  const [name,setName]=useState(box.displayName);
  const [enabled,setEnabled]=useState(box.enabled);
  const [hold,setHold]=useState(box.hold);
  const [size,setSize]=useState(asGigabytes(box.quotaBytes));
  const [messages,setMessages]=useState(String(box.quotaMessages));
  const [retention,setRetention]=useState(box.retentionDays===null?"":String(box.retentionDays));
  const [owner,setOwner]=useState(box.ownerUserId);
  const [confirm,setConfirm]=useState(false);
  const [saved,setSaved]=useState(false);
  const t=(key:TextKey)=>translate(language,key);
  // An unchanged size keeps its exact number of bytes.
  const bytes=size===asGigabytes(box.quotaBytes)?box.quotaBytes:positive(size)===null?null:Math.round(positive(size)!*gibibyte);
  const valid=!!name.trim()&&bytes!==null&&whole(messages)!==null&&(!retention.trim()||whole(retention)!==null);
  const run=(work:()=>Promise<void>)=>void perform(async()=>{setSaved(false);await work();await onChanged();setSaved(true);},true);
  const save=()=>run(()=>api.updateMailbox(box.id,{displayName:name.trim(),enabled,hold,quotaBytes:bytes!,quotaMessages:whole(messages)!,
    retentionDays:retention.trim()?whole(retention):null,ownerUserId:box.kind==="user"?owner:null}));
  const others=users.filter(x=>x.id!==box.ownerUserId);

  return <YStack gap="$3">
    <YStack marginLeft={-8}><Action kind="quiet" disabled={busy} onPress={()=>void perform(onClose,true)}>{"← "+t("mbBack")}</Action></YStack>
    <Paragraph fontSize={20} lineHeight={28} fontWeight="700" style={{wordBreak:"break-all"}}>{box.address}</Paragraph>
    <Muted>{t("mbMessages")+" "+box.messages+" · "+t("mbUsed")+" "+fileSize(box.usedBytes,language)+" / "+fileSize(box.quotaBytes,language)}</Muted>
    {saved&&<Paragraph accessibilityLiveRegion="polite">{t("mailSaved")}</Paragraph>}
    <Card>
      <Subtitle>{t("mbFolders")}</Subtitle>
      {detail.folders.map((x,i)=><Paragraph key={i}>{t(folderNames[x.folder])+": "+x.messages+(x.unread?" ("+x.unread+" "+t("mbUnread")+")":"")}</Paragraph>)}
    </Card>
    <Card>
      <Subtitle>{t("mbRecent")}</Subtitle>
      <Muted>{t("mbPrivate")}</Muted>
      {detail.recent.length===0&&<Paragraph>{t("mbNoRecent")}</Paragraph>}
      {detail.recent.map((x,i)=><Paragraph key={i} fontSize={13} lineHeight={20}>{[new Date(x.receivedAt).toLocaleString(language),
        fileSize(x.size,language),t(x.junk?"folderJunk":"folderInbox"),"SPF "+x.spf,"DKIM "+x.dkim,"DMARC "+x.dmarc,
        t(x.scanned?"mbScanned":"mbNotScanned")].join(" · ")}</Paragraph>)}
    </Card>
    <Card>
      <Subtitle>{t("mbAccess")}</Subtitle>
      {box.ownerUserId&&<Muted>{t("mbOwnerHasAll")}</Muted>}
      {others.length===0&&<Paragraph>{t("mbNoOthers")}</Paragraph>}
      {others.map(user=>{
        const grant=detail.grants.find(x=>x.userId===user.id)??{userId:user.id,read:false,write:false,sendAs:false};
        const set=(change:Partial<api.MailAccess>)=>run(()=>api.setMailboxAccess(box.id,{...grant,...change}));
        return <YStack key={user.id} testID={"access-"+user.id} gap="$1">
          <Paragraph fontWeight="600">{user.displayName}</Paragraph>
          <Actions>
            <Choice disabled={busy} chosen={grant.read} onPress={()=>set(grant.read?{read:false,write:false}:{read:true})}>{t("rightRead")}</Choice>
            <Choice disabled={busy} chosen={grant.write} onPress={()=>set(grant.write?{write:false}:{write:true,read:true})}>{t("rightWrite")}</Choice>
            <Choice disabled={busy} chosen={grant.sendAs} onPress={()=>set({sendAs:!grant.sendAs})}>{t("rightSend")}</Choice>
          </Actions>
        </YStack>;
      })}
    </Card>
    <Card>
      <Subtitle>{t("mbSettings")}</Subtitle>
      <AdminField label={t("mbName")} value={name} onChange={setName} dark={dark} busy={busy} maxLength={100}/>
      {box.kind==="user"&&<><Paragraph fontSize={14} fontWeight="600">{t("mbOwner")}</Paragraph>
        <Actions>{users.filter(x=>x.enabled||x.id===owner).map(x=><Choice key={x.id} disabled={busy} chosen={owner===x.id}
          onPress={()=>setOwner(x.id)}>{x.displayName}</Choice>)}</Actions></>}
      <Actions>
        <Choice disabled={busy} chosen={enabled} onPress={()=>setEnabled(true)}>{t("mbAccepts")}</Choice>
        <Choice disabled={busy} chosen={!enabled} onPress={()=>setEnabled(false)}>{t("mbRefuses")}</Choice>
      </Actions>
      <Choice disabled={busy} chosen={hold} onPress={()=>setHold(!hold)}>{t("mbHoldChoice")}</Choice>
      <AdminField label={t("mbQuotaSize")} value={size} onChange={setSize} dark={dark} busy={busy} maxLength={10}/>
      <AdminField label={t("mbQuotaCount")} value={messages} onChange={setMessages} dark={dark} busy={busy} maxLength={8}/>
      <AdminField label={t("mbRetention")} value={retention} onChange={setRetention} dark={dark} busy={busy} maxLength={5}/>
      <Action kind="primary" disabled={busy||!valid} onPress={save}>{t("saveMailbox")}</Action>
    </Card>
    {confirm?<Card><Paragraph>{t("mbDeleteWarning")}</Paragraph><Actions>
        <Action kind="danger" disabled={busy} onPress={()=>void perform(async()=>{await api.deleteMailbox(box.id);await onClose();},true)}>{t("mbConfirmDelete")}</Action>
        <Action kind="quiet" disabled={busy} onPress={()=>setConfirm(false)}>{t("cancel")}</Action></Actions></Card>
      :<Action kind="danger" disabled={busy} onPress={()=>setConfirm(true)}>{t("mbDelete")}</Action>}
  </YStack>;
}
