import React,{useState} from "react";
import {Button,Paragraph,XStack} from "tamagui";
import {Language,translate} from "./i18n";

export function CopyField({label,value,language}:{label:string;value:string;language:Language}){
 const [outcome,setOutcome]=useState<{value:string;copied:boolean}|null>(null);
 const current=outcome?.value===value?outcome:null;
 const copy=async()=>{
   try{await navigator.clipboard.writeText(value);setOutcome({value,copied:true});}
   // No clipboard on this origin or in this browser: the value stays selectable.
   catch{setOutcome({value,copied:false});}
 };
 return <XStack flexWrap="wrap" alignItems="center" gap="$2">
   <Paragraph>{label}:</Paragraph>
   <Paragraph selectable flexShrink={1}>{value}</Paragraph>
   <Button size="$2" accessibilityLabel={translate(language,"copy")+" "+label} onPress={()=>void copy()}>
     {translate(language,current?.copied?"copied":"copy")}</Button>
   {current&&!current.copied&&<Paragraph accessibilityRole="alert">{translate(language,"copyUnavailable")}</Paragraph>}
 </XStack>;
}
