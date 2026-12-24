import React from "react";
import {Button,Paragraph,XStack,YStack} from "tamagui";
import {Language,TextKey,translate} from "./i18n";
export type Section="overview"|"organizations"|"membership"|"domains"|"senders"|"groups"|"keys"|"delivery"|"deliveryPlatform"|"suppressions"|"audit"|"account";
const tenantSections:Section[]=["overview","membership","domains","senders","groups","keys","delivery","suppressions","audit","account"];
// The platform administrator manages its own organization like any other, and the list of organizations besides.
const platformSections:Section[]=["overview","organizations","deliveryPlatform",...tenantSections.slice(1)];
const labels:Record<Section,TextKey>={overview:"navOverview",organizations:"navOrganizations",membership:"navMembership",domains:"navDomains",senders:"navSenders",groups:"navGroups",keys:"navKeys",delivery:"navDelivery",deliveryPlatform:"navDeliveryPlatform",suppressions:"navSuppressions",audit:"navAudit",account:"navAccount"};
export const sectionsFor=(platform:boolean)=>platform?platformSections:tenantSections;
export function PortalNavigation({platform,section,onSelect,language,busy}:{
 platform:boolean;section:Section;onSelect:(section:Section)=>void;language:Language;busy:boolean;
}){
 const t=(key:TextKey)=>translate(language,key);
 return <YStack gap="$2"><Paragraph fontWeight="600">{t("navTitle")}</Paragraph>
   <XStack flexWrap="wrap" gap="$2">{sectionsFor(platform).map(item=><Button key={item} size="$3" disabled={busy}
     accessibilityState={{selected:item===section}} variant={item===section?undefined:"outlined"} onPress={()=>onSelect(item)}>{t(labels[item])}</Button>)}</XStack>
 </YStack>;
}
