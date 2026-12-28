import React from "react";
import {Button,Paragraph,YStack} from "tamagui";
import {Language,TextKey,translate} from "./i18n";
import {useColors} from "./ui";
export type Section="overview"|"organizations"|"membership"|"services"|"domains"|"dnsConnections"|"senders"|"groups"|"keys"|"templates"|"attachments"|"delivery"|"messages"|"webhooks"|"deliveryPlatform"|"dnsZones"|"suppressions"|"audit"|"account"|"mailDomains"|"mailboxes"|"aliases"|"mailUsers"|"mailSettings"|"subscription"|"marketplace"|"sending"|"sendingPlatform";
type Group={title:TextKey|null;items:Section[];platformOnly?:boolean};
const groups:Group[]=[
  {title:null,items:["overview"]},
  {title:"navGroupEmail",items:["domains","dnsConnections","senders","groups","keys","templates","attachments","delivery","sending","messages","webhooks","suppressions"]},
  {title:"navGroupReceiving",items:["mailDomains","mailboxes","aliases","mailUsers","mailSettings"]},
  {title:"navGroupOrganization",items:["membership","services","subscription","audit","account"]},
  // The platform administrator manages its own organization like any other, and the list of organizations besides.
  {title:"navGroupPlatform",items:["organizations","deliveryPlatform","sendingPlatform","dnsZones","marketplace"],platformOnly:true}];
const names:Record<Section,TextKey>={overview:"navOverview",organizations:"navOrganizations",membership:"navMembership",services:"navServices",domains:"navDomains",dnsConnections:"navDnsConnections",senders:"navSenders",groups:"navGroups",keys:"navKeys",templates:"navTemplates",attachments:"navAttachments",delivery:"navDelivery",messages:"navMessages",webhooks:"navWebhooks",deliveryPlatform:"navDeliveryPlatform",dnsZones:"navDnsZones",suppressions:"navSuppressions",audit:"navAudit",account:"navAccount",mailDomains:"navMailDomains",mailboxes:"navMailboxes",aliases:"navAliases",mailUsers:"navMailUsers",mailSettings:"navMailSettings",subscription:"navSubscription",marketplace:"navMarketplace",sending:"navSending",sendingPlatform:"navSendingPlatform"};
/** The visible name of a section: its navigation label and the title of its page. */
export const titles:Record<Section,TextKey>={overview:"pageOverview",organizations:"pageOrganizations",membership:"pageMembership",services:"pageServices",domains:"pageDomains",dnsConnections:"pageDnsConnections",senders:"pageSenders",groups:"pageGroups",keys:"pageKeys",templates:"pageTemplates",attachments:"pageAttachments",delivery:"pageDelivery",messages:"pageMessages",webhooks:"pageWebhooks",deliveryPlatform:"pageDeliveryPlatform",dnsZones:"pageDnsZones",suppressions:"pageSuppressions",audit:"pageAudit",account:"pageAccount",mailDomains:"pageMailDomains",mailboxes:"pageMailboxes",aliases:"pageAliases",mailUsers:"pageMailUsers",mailSettings:"pageMailSettings",subscription:"pageSubscription",marketplace:"pageMarketplace",sending:"pageSending",sendingPlatform:"pageSendingPlatform"};
/** Sections shown only when the session says so. */
export type Features={subscription:boolean;marketplace:boolean;webhooks:boolean};
const visibleGroups=(platform:boolean,features:Features)=>groups.filter(group=>platform||!group.platformOnly)
  .map(group=>({...group,items:group.items.filter(item=>item!=="subscription"&&item!=="marketplace"&&item!=="webhooks"||features[item])}));
export const sectionsFor=(platform:boolean,features:Features):Section[]=>visibleGroups(platform,features).flatMap(group=>group.items);

export function PortalNavigation({platform,features,section,onSelect,language,busy}:{
  platform:boolean;features:Features;section:Section;onSelect:(section:Section)=>void;language:Language;busy:boolean;
}){
  const t=(key:TextKey)=>translate(language,key);
  const c=useColors();
  return <YStack tag="nav" role="navigation" aria-label={t("navTitle")} gap="$3">
    {visibleGroups(platform,features).map(group=><YStack key={group.items[0]} gap={2}>
      {group.title&&<Paragraph fontSize={12} fontWeight="700" color={c.muted as never} paddingHorizontal={10} paddingBottom={2}>{t(group.title)}</Paragraph>}
      {group.items.map(item=>{
        const here=item===section;
        return <Button key={item} unstyled disabled={busy} aria-label={t(names[item])} aria-current={here?"page":undefined}
          onPress={()=>onSelect(item)} flexDirection="row" alignItems="center" minHeight={36} paddingHorizontal={10} paddingVertical={6}
          borderRadius={8} borderWidth={0} cursor="pointer" backgroundColor={(here?c.tint:"transparent") as never}
          hoverStyle={{backgroundColor:(here?c.tint:c.subtle) as never}}
          focusVisibleStyle={{outlineColor:c.accent as never,outlineStyle:"solid",outlineWidth:3}}>
          <Button.Text ellipse={false} fontSize={14} lineHeight={20} fontWeight={here?"700":"400"}
            color={(here?c.accent:c.text) as never} flexShrink={1} textAlign="left" style={{whiteSpace:"normal"}}>{t(titles[item])}</Button.Text>
        </Button>;
      })}
    </YStack>)}
  </YStack>;
}
