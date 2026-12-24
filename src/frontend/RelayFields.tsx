import React,{useEffect,useState} from "react";
import {Button,Paragraph,XStack,YStack} from "tamagui";
import {AdminField} from "./AdminField";
import * as api from "./api";
import {Language,TextKey,translate} from "./i18n";

const resultTexts:Record<api.RelayTestResult,TextKey>={ok:"testOk",not_configured:"testNotConfigured",dns_failed:"testDnsFailed",
 address_not_allowed:"testAddressNotAllowed",connect_failed:"testConnectFailed",tls_failed:"testTlsFailed",
 authentication_failed:"testAuthFailed",timeout:"testTimeout",failed:"testFailed"};
export const testText=(result:api.RelayTestResult)=>resultTexts[result];

/** The relay form of both delivery panels. The password lives only in this page and only until it is sent. */
export function useRelayForm(){
 const [host,setHost]=useState("");
 const [port,setPort]=useState("587");
 const [tls,setTls]=useState<api.TlsMode>("starttls");
 const [username,setUsername]=useState("");
 const [password,setPassword]=useState("");
 const [saved,setSaved]=useState<api.Relay|null>(null);
 useEffect(()=>{
   const hide=()=>{if(typeof document!=="undefined"&&document.visibilityState!=="visible")setPassword("");};
   if(typeof document!=="undefined")document.addEventListener("visibilitychange",hide);
   return ()=>{if(typeof document!=="undefined")document.removeEventListener("visibilitychange",hide);};
 },[]);
 const show=(relay:api.Relay|null)=>{setSaved(relay);setPassword("");if(!relay)return;
   setHost(relay.host);setPort(String(relay.port));setTls(relay.tls);setUsername(relay.username);};
 const number=/^[1-9][0-9]{0,4}$/.test(port)?Number(port):0;
 const unchanged=!!saved&&saved.host===host.trim()&&saved.port===number&&saved.tls===tls&&saved.username===username;
 const valid=!!host.trim()&&number>=1&&number<=65535&&!!username.trim()&&(!!password||unchanged);
 const input=():api.RelayInput=>({host:host.trim(),port:number,tls,username,...(password?{password}:{})});
 return {host,setHost,port,setPort,tls,setTls,username,setUsername,password,setPassword,saved,show,valid,input};
}

export function RelayFields({form,language,dark,busy}:{form:ReturnType<typeof useRelayForm>;language:Language;dark:boolean;busy:boolean}){
 const t=(key:TextKey)=>translate(language,key);
 return <YStack gap="$3">
   <AdminField label={t("relayHost")} value={form.host} onChange={form.setHost} dark={dark} busy={busy} maxLength={253}/>
   <AdminField label={t("relayPort")} value={form.port} onChange={form.setPort} dark={dark} busy={busy} maxLength={5}/>
   <Paragraph fontWeight="600">{t("relaySecurity")}</Paragraph>
   <XStack flexWrap="wrap" gap="$2">{(["starttls","implicit"] as const).map(mode=><Button key={mode} size="$3" disabled={busy}
     accessibilityState={{selected:form.tls===mode}} variant={form.tls===mode?undefined:"outlined"} onPress={()=>form.setTls(mode)}>{t(mode==="starttls"?"tlsStartTls":"tlsImplicit")}</Button>)}</XStack>
   <AdminField label={t("relayUsername")} value={form.username} onChange={form.setUsername} dark={dark} busy={busy} maxLength={256}/>
   <AdminField label={t("relayPassword")} value={form.password} onChange={form.setPassword} dark={dark} busy={busy} maxLength={1024} secret/>
   {form.saved?.passwordSet&&<Paragraph size="$2">{t("passwordSaved")}</Paragraph>}
 </YStack>;
}
