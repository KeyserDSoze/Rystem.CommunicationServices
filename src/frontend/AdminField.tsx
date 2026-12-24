import React from "react";
import {TextInput,type KeyboardTypeOptions} from "react-native";
import {Paragraph,YStack} from "tamagui";
import {palette} from "./ui";
export function AdminField({label,value,onChange,dark,busy,maxLength,secret=false,keyboardType,onSubmit}:{
 label:string;value:string;onChange:(value:string)=>void;dark:boolean;busy:boolean;maxLength:number;secret?:boolean;
 keyboardType?:KeyboardTypeOptions;onSubmit?:()=>void;
}){
 const c=palette(dark);
 return <YStack gap="$1.5" width="100%" maxWidth={480}><Paragraph fontSize={14} fontWeight="600">{label}</Paragraph>
 <TextInput accessibilityLabel={label} value={value} onChangeText={onChange} editable={!busy} maxLength={maxLength}
   secureTextEntry={secret} onSubmitEditing={onSubmit} keyboardType={keyboardType} autoCapitalize="none" autoCorrect={false} autoComplete="off"
   style={{minHeight:42,paddingVertical:10,paddingHorizontal:12,borderWidth:1,borderRadius:8,fontSize:14,borderColor:c.strong,color:c.text,backgroundColor:c.surface}}/>
 </YStack>;
}
