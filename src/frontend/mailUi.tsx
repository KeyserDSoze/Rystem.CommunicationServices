import React,{useState} from "react";
import {Paragraph} from "tamagui";
import {ApiFailure} from "./api";
import {Language,translate} from "./i18n";
import {Action} from "./ui";
import {Perform,useAutoLoad} from "./useAutoLoad";

/** A section of the mailbox features: the server answers 404 to all of them when they are switched off. */
export function useMailLoad(busy:boolean,perform:Perform,load:()=>Promise<void>){
  const [state,setState]=useState<"loading"|"ready"|"off">("loading");
  const reload=async()=>{
    try{await load();setState("ready");}
    catch(failure){
      if(failure instanceof ApiFailure&&failure.status===404&&!failure.code){setState("off");return;}
      throw failure;
    }
  };
  useAutoLoad(busy,perform,reload);
  return {state,reload};
}
export function MailOff({language}:{language:Language}){
  return <Paragraph>{translate(language,"mailOff")}</Paragraph>;
}
export function Choice({children,chosen,onPress,disabled}:{children:string;chosen:boolean;onPress:()=>void;disabled:boolean}){
  return <Action disabled={disabled} pressed={chosen} onPress={onPress}>{children}{chosen?" ✓":""}</Action>;
}
export const gibibyte=1024**3,mebibyte=1024**2;
export function fileSize(bytes:number,language:Language){
  const units=["B","KB","MB","GB","TB"],step=Math.min(units.length-1,bytes>0?Math.floor(Math.log(bytes)/Math.log(1024)):0);
  return new Intl.NumberFormat(language,{maximumFractionDigits:1}).format(bytes/1024**step)+" "+units[step];
}
/** A positive number as typed, with either decimal separator; null when it is not one. */
export function positive(text:string){
  const value=Number(text.trim().replace(",","."));
  return text.trim()&&Number.isFinite(value)&&value>0?value:null;
}
export const whole=(text:string)=>/^[0-9]{1,9}$/.test(text.trim())&&Number(text.trim())>0?Number(text.trim()):null;
