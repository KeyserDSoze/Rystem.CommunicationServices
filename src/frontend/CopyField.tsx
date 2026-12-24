import React,{useState} from "react";
import {Button,Paragraph,XStack} from "tamagui";
import {Language,translate} from "./i18n";

export function CopyField({label,value,language,display=value,block=false}:{label:string;value:string;language:Language;display?:string;
 /** Several lines, such as a command: keeps the breaks and wraps within the screen. */ block?:boolean}){
 const [outcome,setOutcome]=useState<{value:string;copied:boolean}|null>(null);
 const current=outcome?.value===value?outcome:null;
 const copy=async()=>{
   try{await navigator.clipboard.writeText(value);setOutcome({value,copied:true});}
   // No clipboard on this origin or in this browser: the value stays selectable.
   catch{setOutcome({value,copied:false});}
 };
 const text=<Paragraph selectable flexShrink={1} {...(block?{width:"100%",style:{whiteSpace:"pre-wrap",wordBreak:"break-all",fontFamily:"monospace"}}:{})}>{display}</Paragraph>;
 return <XStack flexWrap="wrap" alignItems="center" gap="$2">
   <Paragraph {...(block?{flexGrow:1}:{})}>{label}:</Paragraph>
   {!block&&text}
   <Button size="$2" accessibilityLabel={translate(language,"copy")+" "+label} onPress={()=>void copy()}>
     {translate(language,current?.copied?"copied":"copy")}</Button>
   {block&&text}
   {current&&!current.copied&&<Paragraph accessibilityRole="alert">{translate(language,"copyUnavailable")}</Paragraph>}
 </XStack>;
}
