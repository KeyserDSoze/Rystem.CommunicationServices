import {test,expect,Page} from "@playwright/test";
import {domainId,mockApi,name,published,section} from "./dns-mock";

const platformId="22222222-2222-4222-8222-222222222222",tenantId="33333333-3333-4333-8333-333333333333";
const addressId="44444444-4444-4444-8444-444444444444",messageId="66666666-6666-4666-8666-666666666666";
const identity=(isPlatformAdministrator:boolean)=>({id:"11111111-1111-4111-8111-111111111111",tenantId:isPlatformAdministrator?platformId:tenantId,
  username:"synthetic",mustChangePassword:false,isPlatformAdministrator});
const button=(page:Page,label:string)=>page.getByRole("button",{name:label,exact:true});
const field=(page:Page,label:string)=>page.getByLabel(label,{exact:true});

const settings={enabled:false,bounceHost:null as string|null,spfInclude:null as string|null,returnPathLabel:"bounce",probeDomains:[] as string[],
  blocklists:["zen.spamhaus.org"],limits:{destinationSessions:2,destinationPerMinute:30,addressSessions:20,tenantConcurrent:10,tenantPerMinute:100},
  warmupCaps:[50,100],revision:1,preflightRequestedAt:null as string|null,addresses:[] as object[],nodes:[] as object[]};
const node={name:"mail-1",localAddresses:["10.0.0.5"],kinds:[3],seenAt:"2026-12-25T09:00:00+00:00"};
const address=(results:[string,string,string][],usable=false)=>({id:addressId,publicAddress:"93.184.215.14",localAddress:"10.0.0.5",
  ehloName:"out.platform.test",enabled:true,paused:false,staticConfirmed:true,revision:1,warmupStartedOn:"2026-12-24",warmupDay:2,sentToday:7,usable,
  checks:[{node:"mail-1",checkedAt:"2026-12-25T09:00:00+00:00",passed:usable,current:true,
    results:results.map(([check,outcome,code])=>({check,outcome,code}))}]});

async function platformPortal(page:Page){
  const server={view:{...settings},writes:[] as {path:string;body:any}[],allowed:["platform_relay"] as string[],paused:false,passed:false};
  await page.route("**/api/admin/**",async route=>{
    const req=route.request(),path=new URL(req.url()).pathname,base="/api/admin/email/delivery";
    if(path.endsWith("/auth/me"))return route.fulfill({json:identity(true)});
    if(path.endsWith("/auth/csrf"))return route.fulfill({json:{token:"synthetic-csrf"}});
    const policy=()=>({organizationId:tenantId,allowed:server.allowed,selected:"platform_relay",revision:0,directPaused:server.paused});
    if(req.method()==="POST"){
      const body=req.postDataJSON();server.writes.push({path,body});
      if(path===base+"/settings"){const {expectedRevision,...saved}=body;server.view={...server.view,...saved,revision:expectedRevision+1};}
      if(path===base+"/addresses")server.view={...server.view,addresses:[address([["outbound_port","failed","port_blocked"],
        ["reverse_dns","failed","ptr_missing"],["spf","failed","not_authorized"],["keys","passed","signed"],["egress_address","inconclusive","egress_unknown"]])]};
      if(path===base+"/preflight")server.view={...server.view,preflightRequestedAt:"2026-12-25T10:00:00+00:00"};
      if(path===base+"/settings/enabled"){
        if(body.enabled&&!server.passed)return route.fulfill({status:409,json:{code:"direct_preflight_required"}});
        server.view={...server.view,enabled:body.enabled,revision:body.expectedRevision+1};
      }
      if(path===base+"/organizations/"+tenantId){server.allowed=body.allowed;return route.fulfill({json:policy()});}
      if(path===base+"/organizations/"+tenantId+"/pause"){server.paused=body.paused;return route.fulfill({json:policy()});}
      return route.fulfill({json:server.view});
    }
    if(path===base+"/settings")return route.fulfill({json:server.view});
    if(path===base+"/platform-relay")return route.fulfill({json:{relay:null,returnPathMode:"sender",revision:0,source:"deployment"}});
    if(path===base+"/unsubscribe")return route.fulfill({json:{publicBaseUrl:null}});
    if(path===base+"/feedback-providers")return route.fulfill({json:{providers:[],addresses:[],bounceHost:null,version:0}});
    if(path===base+"/organizations/"+tenantId)return route.fulfill({json:policy()});
    if(path==="/api/admin/organizations")return route.fulfill({json:[{id:tenantId,name:"Acme",createdAt:"2026-01-01T00:00:00Z",active:true}]});
    return route.fulfill({status:404});
  });
  await page.goto("/");
  await section(page,"Platform delivery section");
  return server;
}

test("the platform operator is told what direct delivery needs, sets it up and reads what each check wants",async({page})=>{
  const server=await platformPortal(page);
  const direct=page.getByTestId("direct-delivery");
  await expect(direct).toContainText("Direct delivery is off. Nothing is sent directly.");
  for(const need of ["A server with a fixed public IP address.","Outbound port 25 open.","Reverse DNS (PTR)","An SPF record","A bounce host:"])
    await expect(direct).toContainText(need);
  await expect(direct).toContainText("run the platform's bounce listener (MailHost with MailHost__Role=mx)");
  await expect(direct).toContainText("No delivery host has reported in the last day.");

  await field(page,"Bounce host name").fill("mx.platform.test");
  await field(page,"SPF record name for your sending IPs").fill("spf.platform.test");
  await field(page,"Domains used to test port 25 (comma separated)").fill("probe.example.org, other.example.org");
  await button(page,"Save direct delivery settings").click();
  await expect(direct.getByText("Direct delivery settings saved.",{exact:true})).toBeVisible();
  expect(server.writes[0]).toEqual({path:"/api/admin/email/delivery/settings",body:{bounceHost:"mx.platform.test",spfInclude:"spf.platform.test",
    returnPathLabel:"bounce",probeDomains:["probe.example.org","other.example.org"],blocklists:["zen.spamhaus.org"],limits:settings.limits,
    warmupCaps:[50,100],expectedRevision:1}});

  await button(page,"Add a sending address").click();
  await field(page,"Public IP address").fill("93.184.215.14");
  await field(page,"Local IP address on the delivery host").fill("10.0.0.5");
  await field(page,"Name the server announces (EHLO)").fill("out.platform.test");
  await expect(button(page,"Save address")).toBeDisabled();
  await button(page,"This public address is fixed (static)").click();
  await button(page,"Save address").click();
  const card=page.getByTestId("direct-address-93.184.215.14");
  await expect(card).toBeVisible();
  expect(server.writes[1]).toEqual({path:"/api/admin/email/delivery/addresses",body:{publicAddress:"93.184.215.14",localAddress:"10.0.0.5",
    ehloName:"out.platform.test",enabled:true,paused:false,staticConfirmed:true,warmup:true,expectedRevision:0}});

  await expect(card).toContainText("Not used: checks have not passed");
  await expect(card).toContainText("Ask your provider to open outbound port 25");
  // Running the checks again cannot help when the host was not told whom to ask.
  await expect(card).toContainText("EmailDelivery__EgressCheckUrl");
  await expect(card).toContainText("Ask whoever gives you the IP to set it to the EHLO name.");
  await expect(card).toContainText("Warm-up day 2 · Sent today: 7");
  // The record to publish is built from the addresses.
  await expect(direct).toContainText("v=spf1 ip4:93.184.215.14 -all");

  await button(page,"Run checks now").click();
  await expect(direct.getByText(/Checks requested\./)).toBeVisible();
  await button(page,"Enable direct delivery").click();
  await expect(page.getByRole("alert")).toContainText("only after at least one sending address passed every check");

  server.passed=true;
  server.view={...server.view,nodes:[node],addresses:[address([["outbound_port","passed","greeted"],["reverse_dns","passed","matches"]],true)]};
  await button(page,"Refresh direct delivery").click();
  await expect(card).toContainText("Ready to send");
  await button(page,"Pause").click();
  await expect.poll(()=>server.writes.at(-1)!.body).toEqual({id:addressId,publicAddress:"93.184.215.14",localAddress:"10.0.0.5",ehloName:"out.platform.test",
    enabled:true,paused:true,staticConfirmed:true,warmup:true,expectedRevision:1});
  await button(page,"Refresh direct delivery").click();
  await button(page,"Enable direct delivery").click();
  await expect(direct).toContainText("Direct delivery is on. Organizations you allow can choose it.");

  await button(page,"Delivery options").click();
  await button(page,"Allow direct delivery").click();
  await button(page,"Save delivery options").click();
  await expect(page.getByText("Delivery options saved.",{exact:true})).toBeVisible();
  expect(server.writes.at(-1)!.body).toEqual({allowed:["platform_relay","direct"],expectedRevision:0});
  await button(page,"Pause direct delivery").click();
  await expect(page.getByText("Direct delivery is paused for this organization: its messages wait.",{exact:true})).toBeVisible();
  expect(server.writes.at(-1)).toEqual({path:`/api/admin/email/delivery/organizations/${tenantId}/pause`,body:{paused:true}});
});

test("direct delivery is explained in Italian and fits a narrow screen",async({page})=>{
  const server=await platformPortal(page);
  server.view={...server.view,nodes:[node],addresses:[address([["blocklist","failed","listed"],["bounce_host","failed","bounce_unreachable"]])]};
  await page.getByRole("button",{name:"Italiano",exact:true}).click();
  await page.setViewportSize({width:360,height:720});
  await button(page,"Aggiorna consegna diretta").click();
  const direct=page.getByTestId("direct-delivery");
  await expect(direct).toContainText("Un server con un indirizzo IP pubblico fisso.");
  await expect(direct).toContainText("L’indirizzo è in una blocklist.");
  await expect(direct).toContainText("Il bounce host non è raggiungibile sulla porta 25.");
  await expect(direct).toContainText("mail-1");
  expect(await page.evaluate(()=>document.documentElement.scrollWidth<=window.innerWidth)).toBe(true);
});

test("an organization choosing direct delivery sees and checks what each domain needs",async({page})=>{
  const domain=(ready:boolean)=>({domainId,domain:"mail.acme.org",ready,missing:ready?[]:["return_mx","spf","dkim"],
    checkedAt:ready?"2026-12-25T10:00:00+00:00":null,records:[
      {id:"return_mx",name:"bounce.mail.acme.org",type:"MX",value:"10 mx.platform.test"},
      {id:"spf",name:"bounce.mail.acme.org",type:"TXT",value:"v=spf1 include:spf.platform.test ~all"},
      {id:"dmarc",name:"_dmarc.mail.acme.org",type:"TXT",value:"v=DMARC1; p=none"}]});
  let ready=false;const writes:{path:string;body:unknown}[]=[];
  await page.route("**/api/admin/**",async route=>{
    const req=route.request(),path=new URL(req.url()).pathname;
    if(path.endsWith("/auth/me"))return route.fulfill({json:identity(false)});
    if(path.endsWith("/auth/csrf"))return route.fulfill({json:{token:"synthetic-csrf"}});
    const readiness=()=>({bounceHost:"mx.platform.test",spfInclude:"spf.platform.test",returnPathLabel:"bounce",domains:[domain(ready)]});
    if(req.method()==="POST"){writes.push({path,body:req.postDataJSON()});ready=true;return route.fulfill({json:readiness()});}
    if(path.endsWith("/email/transport"))return route.fulfill({json:{selected:"direct",status:"selected",allowed:["platform_relay","direct"],
      relay:null,returnPathMode:"sender",retryWindowHours:120,revision:2}});
    if(path.endsWith("/email/sender-readiness"))return route.fulfill({json:readiness()});
    return route.fulfill({status:404});
  });
  await page.goto("/");
  await section(page,"Delivery section");
  await expect(page.getByText(/hands your messages to each recipient's mail server/)).toBeVisible();
  const card=page.getByTestId("readiness-mail.acme.org");
  await expect(card).toContainText("Not ready");
  await expect(card).toContainText("Missing: MX, SPF, DKIM");
  await expect(card).toContainText("mx.platform.test");
  await expect(card).toContainText("v=spf1 include:spf.platform.test ~all");
  await button(page,"Check now: mail.acme.org").click();
  await expect(card).toContainText("Ready for direct delivery");
  expect(writes).toEqual([{path:`/api/admin/email/sender-readiness/${domainId}/check`,body:{}}]);
});

test("the records of a domain delivered directly include the return path mail server",async({page})=>{
  const mock=mockApi({transport:"direct",spfInclude:"spf.platform.test"});
  await mock.attach(page);
  const checks:string[]=[];
  const record=(extra:object)=>({id:"return_mx",purpose:"return_path",name:"bounce."+name,relativeName:"bounce.mail",type:"MX",
    value:"10 mx.platform.test",ttl:3600,requirement:"required",key:null,check:null,...extra});
  let done=false;
  await page.route("**/api/admin/email/domains/*/dns**",async route=>{
    if(!/\/dns(\/verify)?$/.test(new URL(route.request().url()).pathname))return route.fallback();
    const checked=route.request().method()==="POST";
    return route.fulfill({json:{domainId,domain:name,zone:"acme.org",claimed:true,verified:true,enabled:true,policyAllowed:true,
      transport:"direct",spfInclude:{value:"spf.platform.test",source:"platform",editable:false},dkim:"present",
      records:[record({check:!checked?null:done?published("10 mx.platform.test"):{status:"missing",reason:"not_found",observed:[],suggestedValue:null}})],
      checkedAt:checked?"2026-12-25T10:00:00+00:00":null,drift:{checkedAt:null,failure:null,records:[]}}});
  });
  await page.route("**/api/admin/email/sender-readiness**",async route=>{
    checks.push(route.request().method()+" "+new URL(route.request().url()).pathname);
    return route.fulfill({json:{bounceHost:"mx.platform.test",spfInclude:"spf.platform.test",returnPathLabel:"bounce",domains:[]}});
  });
  await page.goto("/");
  await section(page,"Domains section");
  await button(page,"Set up domain").click();
  const card=page.getByTestId("dns-record-return_path");
  await expect(card).toContainText("Where delivery reports come back (return path)");
  await expect(card).toContainText("Priority");
  await expect(card.getByText("10",{exact:true})).toBeVisible();
  await expect(card.getByText("mx.platform.test",{exact:true})).toBeVisible();
  expect(checks).toEqual([]);
  // Once published, what sending needs is recorded at once rather than at the next scheduled check.
  done=true;
  await button(page,"Check again").click();
  await expect(card).toContainText("Published");
  await expect.poll(()=>checks).toEqual([`POST /api/admin/email/sender-readiness/${domainId}/check`]);
});

test("a message delivered directly says why it waits and how it was encrypted",async({page})=>{
  const unit=(state:string,extra:object)=>({transport:"direct",state,attempts:1,nextAttemptAt:"2026-12-25T11:00:00+00:00",
    expiresAt:"2026-12-29T09:00:00+00:00",reason:null,replyCode:null,enhancedStatus:null,completedAt:null,tls:null,...extra});
  const recipient=(state:string)=>({address:"owner@example.org",kind:"to",state,replyCode:null,enhancedStatus:null,
    updatedAt:"2026-12-25T09:00:00+00:00",bounce:null,tls:null});
  const message=(state:string,extra:object)=>({id:messageId,createdAt:"2026-12-25T09:00:00+00:00",completedAt:null,origin:"portal_test",
    state,failure:null,senderId:addressId,from:"noreply@example.com",subject:"Test",retained:true,...extra});
  let current=message("pending",{recipients:[recipient("deferred")],deliveries:[unit("pending",{reason:"no_sending_address"})]});
  await page.route("**/api/admin/**",async route=>{
    const path=new URL(route.request().url()).pathname;
    if(path.endsWith("/auth/me"))return route.fulfill({json:identity(false)});
    if(path.endsWith("/email/senders"))return route.fulfill({json:[]});
    if(path.endsWith("/email/messages"))return route.fulfill({json:{items:[current],next:null}});
    if(path.endsWith("/email/messages/"+messageId))return route.fulfill({json:current});
    return route.fulfill({status:404});
  });
  await page.goto("/");
  await section(page,"Messages section");
  await button(page,"Details").click();
  const shown=page.getByTestId("message-"+messageId);
  await expect(shown.getByText("No sending address passed the checks. The message waits.",{exact:true})).toBeVisible();
  current=message("accepted_by_transport",{recipients:[recipient("accepted")],deliveries:[unit("accepted",{tls:"unverified"})]});
  await button(page,"Refresh messages").click();
  await expect(shown.getByText("Encryption: encrypted, certificate not verified",{exact:true})).toBeVisible();
  // There is no relay between the platform and the recipient.
  await expect(shown).toContainText("Accepted by the recipient's mail server");
  await expect(shown).toContainText("owner@example.org — Accepted by the recipient's server");
  await expect(shown).not.toContainText("relay");
});
