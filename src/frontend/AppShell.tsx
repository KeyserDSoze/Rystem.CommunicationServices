import React,{useEffect,useRef,useState} from "react";
import {H1,Paragraph,XStack,YStack} from "tamagui";
import {Language,TextKey,translate} from "./i18n";
import {Features,PortalNavigation,Section,titles} from "./PortalNavigation";
import {Action,Card,useColors,useWide} from "./ui";

type Preferences={language:Language;onLanguage:()=>void;onTheme:()=>void};
export type Account={username:string;platform:boolean;features:Features};

function Brand({language,heading}:{language:Language;heading:boolean}){
  const c=useColors();
  return <YStack flexShrink={1}>
    {heading?<H1 fontSize={20} lineHeight={28} fontWeight="700">{translate(language,"title")}</H1>
      :<Paragraph fontSize={17} lineHeight={24} fontWeight="700">{translate(language,"title")}</Paragraph>}
    <Paragraph fontSize={13} lineHeight={18} color={c.muted as never}>{translate(language,"subtitle")}</Paragraph>
  </YStack>;
}
function Display({language,onLanguage,onTheme}:Preferences){
  return <><Action kind="quiet" onPress={onLanguage}>{translate(language,"language")}</Action>
    <Action kind="quiet" onPress={onTheme}>{translate(language,"theme")}</Action></>;
}

/** Sign-in and the other steps before the portal opens: one narrow card. */
export function EntryShell({children,...preferences}:Preferences&{children:React.ReactNode}){
  return <YStack tag="main" width="100%" maxWidth={480} alignSelf="center" padding="$4" gap="$4" paddingTop="$6">
    <XStack flexWrap="wrap" justifyContent="space-between" alignItems="center" gap="$2">
      <Brand language={preferences.language} heading/>
      <XStack flexWrap="wrap"><Display {...preferences}/></XStack>
    </XStack>
    <Card>{children}</Card>
  </YStack>;
}

export function PortalShell({account,section,onSelect,busy,onRefresh,onSignOut,children,...preferences}:Preferences&{
  account:Account;section:Section;onSelect:(section:Section)=>void;busy:boolean;onRefresh:()=>void;onSignOut:()=>void;children:React.ReactNode;
}){
  const {language}=preferences;
  const t=(key:TextKey)=>translate(language,key);
  const c=useColors();
  const wide=useWide();
  const [open,setOpen]=useState(false);
  const heading=useRef<HTMLElement>(null);
  const chosen=useRef(false);
  useEffect(()=>{
    if(!open||typeof document==="undefined")return;
    const close=(event:KeyboardEvent)=>{
      if(event.key!=="Escape")return;
      document.querySelector<HTMLElement>('[aria-expanded="true"]')?.focus();
      setOpen(false);
    };
    document.addEventListener("keydown",close);
    return ()=>document.removeEventListener("keydown",close);
  },[open]);
  // The menu that held the focus is gone: continue from the title of the new page.
  useEffect(()=>{if(chosen.current){chosen.current=false;heading.current?.focus();}},[section,open]);
  const select=(next:Section)=>{chosen.current=open;setOpen(false);onSelect(next);};
  const navigation=<PortalNavigation platform={account.platform} features={account.features} section={section} onSelect={select} language={language} busy={busy}/>;
  const who=<YStack flexShrink={1}>
    <Paragraph fontSize={14} lineHeight={18} fontWeight="700" {...(wide?{textAlign:"right"}:{})}>{account.username}</Paragraph>
    <Paragraph fontSize={12} lineHeight={16} color={c.muted as never}>{t(account.platform?"platform":"member")}</Paragraph>
  </YStack>;
  const refresh=<Action kind="quiet" disabled={busy} onPress={onRefresh}>{t("refreshSession")}</Action>;
  const signOut=<Action disabled={busy} onPress={onSignOut}>{t("signOut")}</Action>;
  return <YStack>
    <YStack tag="header" role="banner" backgroundColor={c.surface as never} borderBottomWidth={1} borderColor={c.border as never}>
      {wide?<XStack width="100%" maxWidth={1160} alignSelf="center" alignItems="center" justifyContent="space-between" gap="$3" paddingHorizontal="$4" paddingVertical="$3">
        <Brand language={language} heading={false}/>
        <XStack alignItems="center" gap="$2" flexShrink={1}><Display {...preferences}/>{refresh}
          <YStack width={1} height={28} backgroundColor={c.border as never} marginHorizontal="$2"/>{who}{signOut}</XStack>
      </XStack>:<YStack padding="$3" gap="$2">
        <XStack justifyContent="space-between" alignItems="flex-start" gap="$2">
          <Brand language={language} heading={false}/>
          <Action expanded={open} onPress={()=>setOpen(!open)}>{t("menu")}</Action>
        </XStack>
        <XStack justifyContent="space-between" alignItems="center" gap="$2">{who}{signOut}</XStack>
      </YStack>}
    </YStack>
    {!wide&&open&&<YStack padding="$3" gap="$3" backgroundColor={c.surface as never} borderBottomWidth={1} borderColor={c.border as never}>
      {navigation}
      <XStack flexWrap="wrap" gap="$2" borderTopWidth={1} borderColor={c.border as never} paddingTop="$2"><Display {...preferences}/>{refresh}</XStack>
    </YStack>}
    <XStack width="100%" maxWidth={1160} alignSelf="center" alignItems="flex-start" gap="$5" paddingHorizontal={wide?"$4":"$3"} paddingVertical="$4">
      {/* The padding keeps focus outlines inside the scrolled area. */}
      {wide&&<YStack width={216} flexShrink={0} margin={-3} padding={3} style={{position:"sticky",top:16,maxHeight:"calc(100vh - 32px)",overflowY:"auto"}}>{navigation}</YStack>}
      <YStack tag="main" flex={1} minWidth={0} maxWidth={880} gap="$3">
        <H1 ref={heading as never} tabIndex={-1} fontSize={26} lineHeight={34} fontWeight="700">{t(titles[section])}</H1>
        {children}
      </YStack>
    </XStack>
  </YStack>;
}
