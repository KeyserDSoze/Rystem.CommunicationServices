import React,{createContext,useContext} from "react";
import {useWindowDimensions} from "react-native";
import {Button,H2,Paragraph,XStack,YStack,type YStackProps} from "tamagui";

export const DarkContext=createContext(false);
export const palette=(dark:boolean)=>dark?{page:"#0b0f17",surface:"#131a26",subtle:"#1b2434",border:"#2c384c",strong:"#64748b",
  text:"#f8fafc",muted:"#a8b4c6",accent:"#93c5fd",accentHover:"#bfdbfe",onAccent:"#0b1220",tint:"#1c3050",good:"#86efac",warn:"#fcd34d",bad:"#fca5a5"}
  :{page:"#f4f6f9",surface:"#ffffff",subtle:"#f1f4f8",border:"#dbe1ea",strong:"#7c8aa0",
  text:"#172033",muted:"#4b5870",accent:"#1d4ed8",accentHover:"#1e40af",onAccent:"#ffffff",tint:"#e7eefc",good:"#166534",warn:"#92400e",bad:"#991b1b"};
export const useColors=()=>palette(useContext(DarkContext));
/** Room for a sidebar beside the content. */
export const useWide=()=>useWindowDimensions().width>=900;

type Kind="primary"|"secondary"|"quiet"|"danger";
export function Action({children,onPress,kind="secondary",disabled=false,pressed,expanded,label,align="flex-start",small=false,live=false}:{
  children:React.ReactNode;onPress:()=>void;kind?:Kind;disabled?:boolean;
  /** A choice that stays selected. */ pressed?:boolean;expanded?:boolean;label?:string;align?:"flex-start"|"center"|"stretch";
  /** Beside a value in a row. */ small?:boolean;
  /** Announce a change of the text. */ live?:boolean;
}){
  const c=useColors();
  const look={primary:{background:c.accent,border:c.accent,text:c.onAccent,hover:c.accentHover},
    secondary:{background:c.surface,border:c.strong,text:c.text,hover:c.subtle},
    quiet:{background:"transparent",border:"transparent",text:c.accent,hover:c.subtle},
    danger:{background:c.surface,border:c.bad,text:c.bad,hover:c.subtle}}[kind];
  const chosen=pressed?{background:c.tint,border:c.accent,text:c.text,hover:c.tint}:look;
  return <Button unstyled onPress={onPress} disabled={disabled} aria-label={label}
    aria-pressed={pressed} aria-expanded={expanded}
    alignSelf={align} maxWidth="100%" minHeight={small?32:36} paddingHorizontal={small?10:kind==="quiet"?8:14} paddingVertical={small?4:6} borderRadius={8}
    flexDirection="row" alignItems="center" justifyContent="center" cursor={disabled?"default":"pointer"} opacity={disabled?0.5:1}
    borderWidth={pressed?2:1} borderStyle="solid" borderColor={chosen.border as never} backgroundColor={chosen.background as never}
    hoverStyle={{backgroundColor:chosen.hover as never}} pressStyle={{opacity:0.8}}
    focusVisibleStyle={{outlineColor:c.accent as never,outlineStyle:"solid",outlineWidth:3,outlineOffset:2}}>
    <Button.Text ellipse={false} textAlign="center" fontWeight="600" fontSize={small?13:14} lineHeight={20}
      color={chosen.text as never} aria-live={live?"polite":undefined} flexShrink={1} style={{wordBreak:"break-word",whiteSpace:"normal"}}>{children}</Button.Text>
  </Button>;
}

export function Actions({children,label}:{children:React.ReactNode;/** Names the choices as one group. */ label?:string}){
  return <XStack role={label?"group":undefined} aria-label={label} flexWrap="wrap" alignItems="center" gap="$2">{children}</XStack>;
}
export function Card({children,...props}:YStackProps){
  const c=useColors();
  return <YStack borderWidth={1} borderColor={c.border as never} backgroundColor={c.surface as never} borderRadius={12}
    padding="$4" gap="$3" {...props}>{children}</YStack>;
}
export function Subtitle({children}:{children:React.ReactNode}){
  return <H2 fontSize={18} lineHeight={26} fontWeight="700" marginTop="$2">{children}</H2>;
}
export function Muted({children,testID}:{children:React.ReactNode;testID?:string}){
  const c=useColors();
  return <Paragraph testID={testID} fontSize={13} lineHeight={20} color={c.muted as never}>{children}</Paragraph>;
}
