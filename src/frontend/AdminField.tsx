import React from "react";
import {TextInput} from "react-native";
import {Paragraph,YStack} from "tamagui";
export function AdminField({label,value,onChange,dark,busy,maxLength,secret=false}:{
 label:string;value:string;onChange:(value:string)=>void;dark:boolean;busy:boolean;maxLength:number;secret?:boolean;
}){
 return <YStack gap="$2"><Paragraph fontWeight="600">{label}</Paragraph>
 <TextInput accessibilityLabel={label} value={value} onChangeText={onChange} editable={!busy} maxLength={maxLength}
   secureTextEntry={secret} autoCapitalize="none" autoCorrect={false} autoComplete="off"
   style={{minHeight:46,padding:12,borderWidth:1,borderRadius:8,borderColor:dark?"#64748b":"#94a3b8",color:dark?"#f8fafc":"#172033"}}/>
 </YStack>;
}
