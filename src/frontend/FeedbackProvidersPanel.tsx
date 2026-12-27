import React,{useState} from "react";
import {Paragraph,YStack} from "tamagui";
import {Action,Card,Muted,Subtitle} from "./ui";
import {AdminField} from "./AdminField";
import {CopyField} from "./CopyField";
import {useAutoLoad,Perform} from "./useAutoLoad";
import * as api from "./api";
import {Language,TextKey,translate} from "./i18n";

/** Platform administrator only: whose spam complaint reports are believed, and where they are sent. */
export function FeedbackProvidersPanel({language,dark,busy,perform}:{language:Language;dark:boolean;busy:boolean;perform:Perform}){
  const [value,setValue]=useState<api.FeedbackProviders|null>(null);
  const [text,setText]=useState("");
  const [saved,setSaved]=useState(false);
  const t=(key:TextKey)=>translate(language,key);
  const show=(next:api.FeedbackProviders)=>{setValue(next);setText(next.providers.join(", "));};
  const load=async()=>{setValue(null);setSaved(false);show(await api.readFeedbackProviders());};
  useAutoLoad(busy,perform,load);
  const save=(version:number)=>{
    const providers=text.split(",").map(x=>x.trim()).filter(Boolean);
    void perform(async()=>{setSaved(false);show(await api.saveFeedbackProviders(providers,version));setSaved(true);},true);
  };
  return <YStack testID="feedback-providers" gap="$3">
    <Subtitle>{t("fbTitle")}</Subtitle>
    <Action disabled={busy} onPress={()=>void perform(load,true)}>{t("fbLoad")}</Action>
    {value&&<Card>
      <Paragraph fontSize={14} lineHeight={21}>{t("fbIntro")}</Paragraph>
      {value.bounceHost?<CopyField language={language} label={t("fbAddress")} value={"fbl@"+value.bounceHost} block/>
        :<Paragraph fontSize={14}>{t("fbNoBounce")}</Paragraph>}
      <AdminField label={t("fbProviders")} value={text} onChange={next=>{setText(next);setSaved(false);}} dark={dark} busy={busy} maxLength={4000}/>
      <Muted>{t("fbHelp")}</Muted>
      {value.providers.length===0&&<Paragraph fontSize={14}>{t("fbEmpty")}</Paragraph>}
      <Action kind="primary" disabled={busy} onPress={()=>save(value.version)}>{t("fbSave")}</Action>
      {saved&&<Paragraph>{t("fbSaved")}</Paragraph>}
    </Card>}
  </YStack>;
}
