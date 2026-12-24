import React,{useEffect,useState} from "react";
import {useWindowDimensions} from "react-native";
import {Paragraph,XStack,YStack} from "tamagui";
import {Language,translate} from "./i18n";
import {Action,useColors} from "./ui";

export function CopyField({label,value,language,display=value,block=false}:{label:string;value:string;language:Language;display?:string;
 /** A row with the label aside and the value in its own box: keeps the breaks and wraps within the screen. */ block?:boolean}){
 const [outcome,setOutcome]=useState<{value:string;copied:boolean}|null>(null);
 const current=outcome?.value===value?outcome:null;
 const c=useColors();
 const aside=useWindowDimensions().width>=700;
 useEffect(()=>{
   if(!outcome?.copied)return;
   const timer=setTimeout(()=>setOutcome(null),2000);
   return ()=>clearTimeout(timer);
 },[outcome]);
 const copy=async()=>{
   try{await navigator.clipboard.writeText(value);setOutcome({value,copied:true});}
   // No clipboard on this origin or in this browser: the value stays selectable.
   catch{setOutcome({value,copied:false});}
 };
 const button=<Action small live label={translate(language,"copy")+" "+label} onPress={()=>void copy()}>
   {translate(language,current?.copied?"copied":"copy")}</Action>;
 const failed=current&&!current.copied&&<Paragraph fontSize={13} accessibilityRole="alert">{translate(language,"copyUnavailable")}</Paragraph>;
 if(!block)return <XStack flexWrap="wrap" alignItems="center" gap="$2">
   <Paragraph fontSize={14} color={c.muted as never}>{label}:</Paragraph>
   <Paragraph fontSize={14} selectable flexShrink={1} style={{wordBreak:"break-all"}}>{display}</Paragraph>
   {button}
   {failed}
 </XStack>;
 return <YStack gap="$1">
   <YStack flexDirection={aside?"row":"column"} alignItems={aside?"flex-start":"stretch"} gap={aside?"$3":"$1"}>
     <Paragraph fontSize={13} lineHeight={20} color={c.muted as never} {...(aside?{width:130,paddingTop:6,flexShrink:0}:{})}>{label}</Paragraph>
     <XStack gap="$2" alignItems="flex-start" {...(aside?{flex:1,minWidth:0}:{})}>
       <YStack flexShrink={1} minWidth={0} backgroundColor={c.subtle as never} borderRadius={8} paddingHorizontal={8} paddingVertical={6}>
         <Paragraph selectable fontSize={13} lineHeight={20} style={{whiteSpace:"pre-wrap",wordBreak:"break-all",fontFamily:"monospace"}}>{display}</Paragraph>
       </YStack>
       {button}
     </XStack>
   </YStack>
   {failed}
 </YStack>;
}
