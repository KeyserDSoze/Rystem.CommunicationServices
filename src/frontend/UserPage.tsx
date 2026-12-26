import React,{useEffect,useRef,useState} from "react";
import {ScrollView,useColorScheme} from "react-native";
import {H1,Paragraph,TamaguiProvider,Theme,XStack,YStack,type TamaguiInternalConfig} from "tamagui";
import {AdminField} from "./AdminField";
import * as api from "./api";
import {AppPasswords,ConnectionCard} from "./appPasswordUi";
import {CopyField} from "./CopyField";
import {errorKey} from "./errors";
import {Language,TextKey,translate} from "./i18n";
import {Action,Actions,Card,DarkContext,Muted,Subtitle,palette,useColors} from "./ui";

const outcomes:Record<string,TextKey>={failed:"userOidcFailed",unavailable:"userOidcUnavailable",not_linked:"userNotLinked"};

/** What the provider's answer left in the address: read once and removed. */
function takeOutcome():TextKey|null{
  if(typeof window==="undefined")return null;
  const value=new URLSearchParams(window.location.hash.slice(1)).get("signin");
  if(window.location.hash)window.history.replaceState(null,"",window.location.pathname);
  return value?outcomes[value]??null:null;
}

/** The mail settings page: a mail user's own app passwords and connection settings, at /user. */
export function UserPage({config}:{config:TamaguiInternalConfig}){
  const systemTheme=useColorScheme();
  const [theme,setTheme]=useState<"light"|"dark">(systemTheme==="dark"?"dark":"light");
  const [language,setLanguage]=useState<Language>("en");
  const dark=theme==="dark",colors=palette(dark);
  return <TamaguiProvider config={config} defaultTheme={theme}>
    <Theme name={theme}>
      <DarkContext.Provider value={dark}>
        <YStack flex={1} backgroundColor={colors.page as never}>
          <MailSettings language={language} dark={dark}
            onLanguage={()=>setLanguage(language==="en"?"it":"en")} onTheme={()=>setTheme(dark?"light":"dark")}/>
        </YStack>
      </DarkContext.Provider>
    </Theme>
  </TamaguiProvider>;
}

function MailSettings({language,dark,onLanguage,onTheme}:{language:Language;dark:boolean;onLanguage:()=>void;onTheme:()=>void}){
  const c=useColors();
  const t=(key:TextKey)=>translate(language,key);
  // Undefined until the server has said whether there is a session.
  const [session,setSession]=useState<api.MailUserSession|null|undefined>(undefined);
  const [passwords,setPasswords]=useState<api.AppPassword[]>([]);
  const [providers,setProviders]=useState<{id:string;name:string}[]|null>(null);
  const [address,setAddress]=useState("");
  const [code,setCode]=useState("");
  const [outcome,setOutcome]=useState<TextKey|null>(null);
  const [unlinked,setUnlinked]=useState<string|null>(null);
  const [error,setError]=useState<TextKey|null>(null);
  const [busy,setBusy]=useState(false);
  const running=useRef(false);

  const signedOut=()=>{setSession(null);setPasswords([]);setProviders(null);setCode("");};
  async function perform(action:()=>Promise<void>,refused?:(failure:api.ApiFailure)=>TextKey|null){
    if(running.current)return;
    running.current=true;setBusy(true);setError(null);setOutcome(null);
    try{await action();}
    catch(failure){
      const known=failure instanceof api.ApiFailure?refused?.(failure):null;
      // Without a more precise meaning, "not signed in" means the session ended.
      if(!known&&failure instanceof api.ApiFailure&&failure.status===401)signedOut();
      setError(known??errorKey(failure));
    }finally{running.current=false;setBusy(false);}
  }
  async function load(){
    const current=await api.mailUserSession();
    if(current)setPasswords(await api.ownAppPasswords());
    setSession(current);
  }
  const started=useRef(false);
  useEffect(()=>{
    if(started.current)return;
    started.current=true;
    const left=takeOutcome();
    void perform(async()=>{
      try{if(left==="userNotLinked")setUnlinked(await api.unlinkedIdentifier());}
      finally{await load();}
    }).then(()=>setOutcome(left));
  },[]);

  const proceed=()=>{
    if(!address.includes("@"))return;
    void perform(async()=>setProviders(await api.mailSignInOptions(address.trim())));
  };
  const redeem=()=>{
    const value=code.trim();
    if(!value)return;
    setCode("");
    void perform(async()=>{await api.redeemInvitation(address.trim(),value);await load();},
      failure=>failure.status===401?"userSignInFailed":null);
  };
  const provider=(id:string)=>void perform(async()=>window.location.assign(await api.startProviderSignIn(address.trim(),id)),
    failure=>failure.status===409?"userOidcUnavailable":null);
  const signOut=()=>{
    if(!session)return;
    void perform(async()=>{await api.mailUserSignOut(session.csrfToken);signedOut();});
  };
  const message=error??outcome;

  return <>
    {message&&<YStack paddingHorizontal={20} paddingVertical="$2" backgroundColor={c.surface as never} borderBottomWidth={2} borderColor={c.bad as never}>
      <Paragraph accessibilityRole="alert" width="100%" maxWidth={720} alignSelf="center" fontWeight="600" color={c.bad as never}>{t(message)}</Paragraph>
    </YStack>}
    <ScrollView contentContainerStyle={{flexGrow:1}}>
      <YStack tag="main" width="100%" maxWidth={session?720:480} alignSelf="center" padding="$4" gap="$4" paddingTop="$6">
        <XStack flexWrap="wrap" justifyContent="space-between" alignItems="center" gap="$2">
          <YStack flexShrink={1}>
            <H1 fontSize={20} lineHeight={28} fontWeight="700">{t("userTitle")}</H1>
            <Paragraph fontSize={13} lineHeight={18} color={c.muted as never}>{t("title")}</Paragraph>
          </YStack>
          <XStack flexWrap="wrap">
            <Action kind="quiet" onPress={onLanguage}>{t("language")}</Action>
            <Action kind="quiet" onPress={onTheme}>{t("theme")}</Action>
          </XStack>
        </XStack>
        {outcome==="userNotLinked"&&unlinked&&<Card>
          <CopyField language={language} label={t("userIdentifier")} value={unlinked} block/>
        </Card>}
        {session===undefined?<Card>
          <Paragraph>{t("checking")}</Paragraph>
          {!busy&&<Action onPress={()=>void perform(load)}>{t("retry")}</Action>}
        </Card>:session?<>
          <Card>
            <Paragraph fontSize={17} fontWeight="700">{session.displayName}</Paragraph>
            <Paragraph>{t("signedIn")+" "+session.address}</Paragraph>
            <Action disabled={busy} onPress={signOut}>{t("signOut")}</Action>
          </Card>
          <ConnectionCard language={language} connection={session.connection} addresses={[session.address]}>
            <Muted>{t("userAutomatic")}</Muted>
          </ConnectionCard>
          <AppPasswords language={language} dark={dark} busy={busy} passwords={passwords} canCreate
            notice={t("userTell")} revokeTell={t("userRevokeTell")}
            onCreate={(name,scopes,days,shown)=>void perform(async()=>{
              shown(await api.createOwnAppPassword(session.csrfToken,name,scopes,days));
              setPasswords(await api.ownAppPasswords());
            })}
            onRevoke={(id,done)=>void perform(async()=>{
              await api.revokeOwnAppPassword(session.csrfToken,id);done();
              setPasswords(await api.ownAppPasswords());
            })}/>
        </>:<Card>
          <Muted>{t("userIntro")}</Muted>
          {providers===null?<>
            <AdminField label={t("userAddress")} value={address} onChange={setAddress} dark={dark} busy={busy} maxLength={254}
              keyboardType="email-address" onSubmit={proceed}/>
            <Action kind="primary" disabled={busy||!address.includes("@")} onPress={proceed}>{t("userContinue")}</Action>
          </>:<>
            <Paragraph fontWeight="700">{address.trim()}</Paragraph>
            {providers.length>0&&<Actions>{providers.map(x=><Action key={x.id} kind="primary" disabled={busy}
              onPress={()=>provider(x.id)}>{t("userProvider")+" "+x.name}</Action>)}</Actions>}
            <Subtitle>{t("userCodeTitle")}</Subtitle>
            <Muted>{t("userCodeHelp")}</Muted>
            <AdminField label={t("userCode")} value={code} onChange={setCode} dark={dark} busy={busy} maxLength={64} onSubmit={redeem}/>
            <Actions>
              <Action kind={providers.length>0?"secondary":"primary"} disabled={busy||!code.trim()} onPress={redeem}>{t("userCodeSignIn")}</Action>
              <Action kind="quiet" disabled={busy} onPress={()=>{setProviders(null);setCode("");}}>{t("userOtherAddress")}</Action>
            </Actions>
          </>}
        </Card>}
      </YStack>
    </ScrollView>
  </>;
}
