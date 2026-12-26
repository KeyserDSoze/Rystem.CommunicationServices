// A scripted administration API for the domain setup screens. Shapes follow DnsProvisioningEndpoints.cs.
import {expect,type Page,type Route} from "@playwright/test";

export const domainId="33333333-3333-4333-8333-333333333333",tenantId="22222222-2222-4222-8222-222222222222",keyId="44444444-4444-4444-8444-444444444444";
export const name="mail.acme.org",zone="acme.org",include="spf.relay.net";
export const txtName="_rystem-verification."+name,txtValue="rystem-verification="+"ab".repeat(32);
const selector="s"+keyId.replace(/-/g,"");
export const dkimName=selector+"._domainkey."+name,dkimValue="v=DKIM1; k=rsa; h=sha256; p="+"QUJD".repeat(98);
export const spfValue="v=spf1 include:"+include+" ~all",dmarcValue="v=DMARC1; p=none";

export interface Check {status:string;reason:string|null;observed:string[];suggestedValue:string|null}
export const published=(...observed:string[]):Check=>({status:"published",reason:null,observed,suggestedValue:null});
export const problem=(status:string,reason:string,observed:string[]=[],suggestedValue:string|null=null):Check=>({status,reason,observed,suggestedValue});

export function mockApi(overrides:Partial<State>={}){
  const state:State={verified:true,enabled:true,transport:"platform_relay",spfInclude:include,key:"pending",keyVerified:false,
    dkim:true,checks:{},throttled:false,senders:0,calls:[],settings:[],...overrides};
  const session={id:"11111111-1111-4111-8111-111111111111",tenantId,username:"tenant",mustChangePassword:false,isPlatformAdministrator:false};
  const domain=()=>({id:domainId,name,txtName,txtValue,verified:state.verified,
    verifiedUntil:state.verified?"2099-01-01T00:00:00Z":null,claimed:state.verified,enabled:state.enabled});
  const key=()=>({id:keyId,domainId,selector,txtName:dkimName,txtValue:dkimValue,txtSegments:[dkimValue.slice(0,255),dkimValue.slice(255)].filter(Boolean),
    publicKey:"QUJD".repeat(98),createdAt:"2026-01-01T00:00:00Z",status:state.key,publicationVerified:state.keyVerified,
    publicationVerifiedUntil:state.keyVerified?"2099-01-01T00:00:00Z":null});
  function view(checked:boolean){
    const record=(id:string,purpose:string,recordName:string,value:string|null,requirement:string,extra:object={})=>({
      id,purpose,name:recordName,relativeName:recordName===zone?"@":recordName.slice(0,-zone.length-1),type:"TXT",value,ttl:3600,requirement,key:null,
      check:checked?state.checks[purpose]??problem(value===null?"not_configured":"missing",value===null?"not_configured":"not_found"):null,...extra});
    const records=[record("ownership","ownership",txtName,txtValue,"required")];
    if(state.verified&&state.enabled){
      if(state.dkim&&state.key)records.push(record("dkim:"+keyId,"dkim",dkimName,dkimValue,"required",
        {key:{id:keyId,status:state.key,publicationVerified:state.keyVerified}}));
      records.push(record("spf","spf",name,state.spfInclude?"v=spf1 include:"+state.spfInclude+" ~all":null,"recommended"));
      records.push(record("dmarc","dmarc","_dmarc."+name,dmarcValue,"recommended"));
      // Asked for once receiving is turned on for the domain.
      if(state.inbound)records.push(record("inbound_mx","inbound",name,"10 mx.platform.test","required",{type:"MX"}));
      // Asked for once the domain has mailboxes and mail program access is published.
      if(state.services)records.push(record("srv_imaps","client_discovery","_imaps._tcp."+name,"0 1 993 imap.platform.test","recommended",{type:"SRV"}),
        record("srv_submissions","client_discovery","_submissions._tcp."+name,"0 1 465 smtp.platform.test","recommended",{type:"SRV"}));
    }
    return {domainId,domain:name,zone,claimed:state.verified,verified:state.verified,enabled:state.enabled,policyAllowed:true,
      transport:state.transport,spfInclude:{value:state.spfInclude,
        source:state.spfInclude===null?null:state.transport==="tenant_relay"?"organization":"platform",editable:state.transport==="tenant_relay"},
      dkim:!state.dkim?"disabled":state.key?"present":"none",records,checkedAt:checked?new Date().toISOString():null,
      drift:state.drift??{checkedAt:null,failure:null,records:[]}};
  }
  const codes=["domain_verified","dns_proof","dkim_active","sender_enabled","api_key","transport","queue","retention","public_api","test_message"];
  async function handle(route:Route){
    const req=route.request(),path=new URL(req.url()).pathname,method=req.method();
    state.calls.push(method+" "+path);
    if(path.endsWith("/auth/me"))return route.fulfill({json:session});
    if(path.endsWith("/auth/csrf"))return route.fulfill({json:{token:"synthetic-csrf"}});
    if(method==="POST"&&req.headers()["x-csrf-token"]!=="synthetic-csrf")return route.fulfill({status:400,json:{code:"csrf_invalid"}});
    const domains="/api/admin/email/domains",one=domains+"/"+domainId;
    if(path===domains)return route.fulfill({json:[domain()]});
    if(path===one+"/dns")return route.fulfill({json:view(false)});
    if(path===one+"/dns/verify")return state.throttled
      ?route.fulfill({status:429,headers:{"Retry-After":"60"},json:{code:"throttled"}})
      :route.fulfill({json:view(true)});
    if(path===one+"/dns/settings"){
      const body=req.postDataJSON() as {spfInclude:string|null};
      state.settings.push(body.spfInclude);
      state.spfInclude=body.spfInclude?.replace(/^include:/,"")??null;
      return route.fulfill({json:view(false)});
    }
    if(path===one+"/verify"){state.verified=true;return route.fulfill({json:domain()});}
    if(path===one+"/dkim"&&method==="POST"){state.key="pending";return route.fulfill({status:201,json:key()});}
    if(path===one+"/dkim")return route.fulfill({json:state.key?[key()]:[]});
    if(path===one+"/dkim/"+keyId+"/verify"){state.keyVerified=true;return route.fulfill({json:key()});}
    if(path===one+"/dkim/"+keyId+"/activate"){state.key="active";return route.fulfill({status:204});}
    if(path==="/api/admin/email/senders")return route.fulfill({json:Array.from({length:state.senders},(_,i)=>({
      id:"5555555"+i+"-5555-4555-8555-555555555555",domainId,address:"sales"+i+"@"+name,enabled:true,version:0,displayName:null,profileVersion:0}))});
    if(path==="/api/admin/email/readiness")return route.fulfill({json:{state:"ready",publicApiBaseUrl:null,exampleSenderId:null,exampleFrom:null,
      checks:codes.map(code=>({code,state:"ok",reason:null,until:null}))}});
    return route.fulfill({status:404});
  }
  return {state,attach:async(page:Page)=>{await page.route("**/api/admin/**",handle);}};
}
export interface State {
  verified:boolean;enabled:boolean;transport:string|null;spfInclude:string|null;key:"pending"|"active"|null;keyVerified:boolean;
  inbound?:boolean;services?:boolean;
  dkim:boolean;checks:Record<string,Check>;throttled:boolean;senders:number;calls:string[];settings:(string|null)[];
  drift?:{checkedAt:string|null;failure:string|null;records:object[]};
}

/** Chooses a section; on a narrow screen the sections are behind the menu. */
export async function section(page:Page,name:string){
  const menu=page.getByRole("button",{name:"Menu",exact:true});
  if(page.viewportSize()!.width<900)await menu.click();
  await page.getByRole("button",{name,exact:true}).click();
}
export async function openSetup(page:Page,language:"en"|"it"="en"){
  await page.goto("/");
  const it=language==="it";
  if(it){
    // The signed-in header replaces the loading one; on a narrow screen the language is in the menu.
    await expect(page.getByRole("banner")).toBeVisible();
    const menu=page.getByRole("button",{name:"Menu",exact:true}),narrow=page.viewportSize()!.width<900;
    if(narrow)await menu.click();
    await page.getByRole("button",{name:"Italiano",exact:true}).click();
    if(narrow)await menu.click();
  }
  await section(page,it?"Sezione domini":"Domains section");
  await page.getByRole("button",{name:it?"Configura il dominio":"Set up domain",exact:true}).click();
}
