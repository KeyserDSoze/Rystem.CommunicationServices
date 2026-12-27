import {expect,test,type Page} from "@playwright/test";

const tenantId="22222222-2222-4222-8222-222222222222",id="33333333-3333-4333-8333-333333333333",at="2026-01-01T00:00:00Z";
const button=(page:Page,name:string)=>page.getByRole("button",{name,exact:true});
// Every read a section needs, with one item each so that "loaded" is visible.
async function portal(page:Page,platform=false){
  const calls:string[]=[];
  await page.route("**/api/admin/**",route=>{
    const request=route.request(),path=new URL(request.url()).pathname,json=(value:unknown)=>route.fulfill({json:value});
    if(path.endsWith("/auth/me"))return json({id,tenantId,username:"owner",mustChangePassword:false,isPlatformAdministrator:platform});
    if(path.endsWith("/auth/csrf"))return json({token:"synthetic-csrf"});
    calls.push(request.method()+" "+path.replace("/api/admin/",""));
    if(path.endsWith("/email/domains"))return json([{id,name:"example.test",txtName:"_rystem-verification.example.test",txtValue:"proof",verified:true,verifiedUntil:null,claimed:true,enabled:true}]);
    if(path.endsWith("/senders"))return json([{id,domainId:id,address:"sales@example.test",enabled:true,version:0,displayName:null,profileVersion:0}]);
    if(path.endsWith("/sender-groups"))return json([{id,name:"Operations",enabled:true,version:0,senderIds:[]}]);
    if(path.endsWith("/api-keys"))return json([{id,name:"Integration",createdAt:at,expiresAt:"2099-01-01T00:00:00Z",revokedAt:null,replacedBy:null,grants:[{action:"email.send",target:"sender",targetId:id}]}]);
    if(path.endsWith("/suppressions/list"))return json({entries:[],nextAfter:null});
    if(path.endsWith("/suppressions/hold"))return json({held:false,hold:null});
    if(path.endsWith("/unsubscribes/list"))return json({entries:[],nextAfter:null});
    if(path.endsWith("/delivery/unsubscribe"))return json({publicBaseUrl:null});
    if(path.endsWith("/delivery/feedback-providers"))return json({providers:[],addresses:[],bounceHost:null,version:0});
    if(path.endsWith("/email/sending"))return json({level:"standard",limits:{perHour:2000,perDay:10000,perMessage:20},used:{lastHour:1,lastDay:2},
      failures:{answered:0,permanent:0,windowHours:24,minimumAnswered:100,minimumFailures:20,percent:10,automaticPause:true},
      complaints:{answered:0,complaints:0,windowHours:168,minimumComplaints:5,perMille:3},paused:null,history:[]});
    if(path.endsWith("/email/transport"))return json({selected:"platform_relay",status:"selected",allowed:["platform_relay"],relay:null,returnPathMode:"sender",retryWindowHours:24,revision:1});
    if(path.endsWith("/platform-relay"))return json({relay:null,returnPathMode:"sender",revision:0,source:"deployment"});
    if(path.endsWith("/delivery/settings"))return json({enabled:false,bounceHost:null,spfInclude:null,returnPathLabel:"bounce",probeDomains:[],blocklists:["zen.spamhaus.org"],
      limits:{destinationSessions:2,destinationPerMinute:30,addressSessions:20,tenantConcurrent:10,tenantPerMinute:100},warmupCaps:[50],revision:1,preflightRequestedAt:null,addresses:[],nodes:[]});
    if(path.endsWith("/organizations"))return json([{id:tenantId,name:"Platform",createdAt:at,active:true}]);
    if(path.endsWith("/organizations/current"))return json({id:tenantId,name:"Example",createdAt:at});
    if(path.endsWith("/organizations/current/services"))return json([{id,name:"Main",isDefault:true,archived:false,version:0,domains:1,senders:1,apiKeys:1,mailboxes:0}]);
    if(path.endsWith("/administrators"))return json([{id,tenantId,username:"owner",enabled:true,mustChangePassword:false,isPlatformAdministrator:platform}]);
    if(path.endsWith("/audit"))return json([]);
    if(path.endsWith("/auth/mfa"))return json({enrolled:true,recoveryCodesRemaining:7});
    return route.fulfill({status:404});
  });
  await page.goto("/");
  return calls;
}

const sections:[string,string,string,string[]][]=[
  ["Domains","example.test","Refresh domains",["GET email/domains"]],
  ["Senders","sales@example.test","Refresh senders",["GET email/senders","GET email/domains"]],
  ["Sender groups","Operations","Refresh sender groups",["GET email/sender-groups","GET email/senders"]],
  ["API keys","Integration","Refresh API keys",["GET email/api-keys"]],
  ["Suppressions","No suppressions on this page.","Refresh suppressions and hold",["POST email/suppressions/list","GET email/suppressions/hold","POST email/unsubscribes/list"]],
  ["Delivery","Delivery option in use: Platform relay","Refresh delivery settings",["GET email/transport"]],
  ["Membership","Password changed","Refresh administrators",["GET organizations/current/administrators","GET organizations/current"]],
  ["Services","First service: it can't be archived.","Refresh services",["GET organizations/current/services"]],
  ["Audit","No recent audit events.","Latest 50 events",["GET organizations/current/audit"]],
  ["Sending limits","Last hour: 1 of 2,000 recipients","Refresh sending limits",["GET email/sending"]],
  ["Account","Unused recovery codes: 7","Refresh second factor status",["GET auth/mfa"]]];

for(const [name,shown,refresh,expected] of sections){
  test(name+" loads when opened and can be refreshed",async({page})=>{
    const calls=await portal(page);
    // The overview reads its own status when the portal opens, and the portal the organization's services and pause.
    await expect.poll(()=>calls).toContain("GET email/sending");
    await expect.poll(()=>calls).toContain("GET email/readiness");
    await expect.poll(()=>calls).toContain("GET organizations/current/services");
    calls.length=0;
    await button(page,name+" section").click();
    await expect(page.getByText(shown,{exact:false}).first()).toBeVisible();
    // Each read once: an automatic load is not repeated.
    await page.waitForTimeout(300);
    expect([...calls].sort()).toEqual([...expected].sort());
    await button(page,refresh).click();
    await expect.poll(()=>calls.length).toBe(expected.length+(name==="Membership"?1:expected.length));
  });
}

test("platform sections load when opened",async({page})=>{
  const calls=await portal(page,true);
  await expect.poll(()=>calls).toContain("GET email/sending");
  await expect.poll(()=>calls).toContain("GET email/readiness");
  await expect.poll(()=>calls).toContain("GET organizations/current/services");
  calls.length=0;
  await button(page,"Organizations section").click();
  await expect(page.getByText("Platform",{exact:true}).first()).toBeVisible();
  await expect(button(page,"Refresh organizations")).toBeVisible();
  expect(calls).toEqual(["GET organizations"]);
  calls.length=0;
  await button(page,"Platform delivery section").click();
  await expect(page.getByText("No relay is saved here",{exact:false})).toBeVisible();
  await expect(button(page,"Delivery options")).toBeVisible();
  await page.waitForTimeout(300);
  expect([...calls].sort()).toEqual(["GET email/delivery/feedback-providers","GET email/delivery/platform-relay","GET email/delivery/settings",
    "GET email/delivery/unsubscribe","GET organizations"]);
});

test("a failed automatic load is not retried by itself",async({page})=>{
  let calls=0;
  await page.route("**/api/admin/**",route=>{
    const path=new URL(route.request().url()).pathname;
    if(path.endsWith("/auth/me"))return route.fulfill({json:{id,tenantId,username:"owner",mustChangePassword:false,isPlatformAdministrator:false}});
    if(path.endsWith("/senders")||path.endsWith("/domains")){calls++;return route.fulfill({status:429,headers:{"Retry-After":"60"},json:{code:"throttled"}});}
    return route.fulfill({status:404});
  });
  await page.goto("/");
  await button(page,"Senders section").click();
  await expect(page.getByRole("alert")).toContainText("Too many attempts");
  await page.waitForTimeout(500);
  expect(calls).toBeLessThanOrEqual(2);
  await expect(button(page,"Refresh senders")).toBeEnabled();
});
