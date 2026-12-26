import React,{useEffect,useState} from "react";
import {Paragraph} from "tamagui";
import {Action,Actions,Muted,Subtitle} from "./ui";
import {AdminField} from "./AdminField";
import {CopyField} from "./CopyField";
import {useAutoLoad,Perform} from "./useAutoLoad";
import * as api from "./api";
import {Language,TextKey,translate} from "./i18n";

/** What a sign-in with Microsoft came back with. */
export function readEntraReturn():string|null{
  if(typeof window==="undefined"||!window.location?.search)return null;
  return new URLSearchParams(window.location.search).get("entra");
}

interface Props {language:Language;dark:boolean;busy:boolean;perform:Perform;onDone:()=>void;onSignedIn:()=>void}

// What is left to do after Microsoft: choose an organization, give a code, or ask to be added.
function EntraSteps({language,dark,busy,perform,onDone,onSignedIn}:Props){
  const t=(key:TextKey)=>translate(language,key);
  const [pending,setPending]=useState<api.EntraPending|null>(null);
  const [code,setCode]=useState("");
  useAutoLoad(busy,perform,async()=>{const found=await api.entraPending();if(found)setPending(found);else onDone();});
  const finish=(action:()=>Promise<void>)=>void perform(async()=>{
    try{await action();}
    catch(failure){
      if(failure instanceof api.ApiFailure&&failure.code==="mfa_required"){setPending(old=>old&&{...old,step:"code",organizations:[]});return;}
      throw failure;
    }
    onDone();onSignedIn();
  });
  const leave=()=>void perform(async()=>{try{await api.entraCancel();}finally{onDone();}});
  const back=<Action kind="quiet" disabled={busy} onPress={leave}>{t("entraBack")}</Action>;
  if(!pending)return <>{back}</>;
  if(pending.step==="choose")return <>
    <Subtitle>{t("entraChooseTitle")}</Subtitle>
    <Actions>{pending.organizations.map(x=><Action key={x.id} disabled={busy} onPress={()=>finish(()=>api.entraSelect(x.id))}>{x.name}</Action>)}</Actions>
    {back}
  </>;
  if(pending.step==="unknown")return <>
    <Subtitle>{t("entraUnknownTitle")}</Subtitle>
    <Paragraph>{t("entraUnknown")}</Paragraph>
    <CopyField language={language} label={t("entraDirectoryId")} value={pending.entraTenantId} block/>
    <CopyField language={language} label={t("entraObjectId")} value={pending.entraObjectId} block/>
    {back}
  </>;
  const verify=()=>{
    const factor=code.trim();
    if(!factor)return;
    setCode("");
    finish(()=>api.entraSecondFactor(factor));
  };
  return <>
    <Subtitle>{t("secondFactorTitle")}</Subtitle>
    <Muted>{t("mfaCodeHelp")}</Muted>
    <AdminField label={t("mfaCodeLabel")} value={code} onChange={setCode} dark={dark} busy={busy} maxLength={40} onSubmit={verify}/>
    <Actions><Action kind="primary" disabled={busy||!code.trim()} onPress={verify}>{t("verifyCode")}</Action>{back}</Actions>
  </>;
}

/** The sign-in page: the password form, and Microsoft where the server offers it. */
export function EntraSignIn({outcome,children,...props}:Props&{outcome:string|null;children:React.ReactNode}){
  const {language,busy,perform,onDone}=props;
  const t=(key:TextKey)=>translate(language,key);
  const [offered,setOffered]=useState(false);
  useEffect(()=>{
    let alive=true;
    void api.entraOffered().then(x=>{if(alive)setOffered(x);});
    return ()=>{alive=false;};
  },[]);
  if(outcome==="choose"||outcome==="code"||outcome==="unknown")return <EntraSteps {...props}/>;
  const microsoft=()=>void perform(async()=>{onDone();window.location.assign(await api.entraStart());});
  return <>
    {outcome==="failed"&&<Paragraph accessibilityRole="alert">{t("entraFailed")}</Paragraph>}
    {children}
    {offered&&<>
      <Action disabled={busy} onPress={microsoft}>{t("signInMicrosoft")}</Action>
      <Muted>{t("entraHelp")}</Muted>
    </>}
  </>;
}
