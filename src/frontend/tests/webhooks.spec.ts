import {test,expect,Page,Route} from "@playwright/test";
import {section} from "./dns-mock";

const tenantId="22222222-2222-4222-8222-222222222222",id="11111111-1111-4111-8111-111111111111";
const hook="33333333-3333-4333-8333-333333333333",delivery="44444444-4444-4444-8444-444444444444",older="55555555-5555-4555-8555-555555555555";
const identity={id,tenantId,username:"owner",mustChangePassword:false,isPlatformAdministrator:false,webhooks:true};
const secret="whsec_"+"A".repeat(43)+"=",nextSecret="whsec_"+"B".repeat(43)+"=";
const url="https://hooks.example.com/mail";
const button=(page:Page,name:string)=>page.getByRole("button",{name,exact:true});
const text=(page:Page,value:string)=>page.getByText(value,{exact:true});

const endpoint=(changes:object={})=>({id:hook,url,types:null,includeRecipient:false,state:"active",disabledReason:null,version:1,
  createdAt:"2026-12-27T08:00:00Z",updatedAt:"2026-12-27T08:00:00Z",failingSince:null,lastSuccessAt:null,lastFailureAt:null,
  lastFailure:null,lastStatus:null,previousSecretExpiresAt:null,waiting:0,testing:false,...changes});
const sent=(changes:object={})=>({id:delivery,eventId:"evt_"+"a".repeat(32),type:"email.bounced",state:"failed",attempts:2,
  replayed:false,createdAt:"2026-12-27T09:00:00Z",nextAttemptAt:null,completedAt:"2026-12-27T09:05:00Z",
  history:[{number:1,at:"2026-12-27T09:00:01Z",statusCode:500,durationMs:120,failure:"status"},
    {number:2,at:"2026-12-27T09:00:07Z",statusCode:null,durationMs:10000,failure:"timeout"}],...changes});

interface Server {session:object;hooks:object[];pages:Record<string,object>;calls:string[];
  writes:{path:string;body:unknown}[];answer:(path:string,body:any)=>{status:number;json?:unknown}}
async function portal(page:Page,changes:Partial<Server>={}):Promise<Server>{
  const server:Server={session:identity,hooks:[],pages:{},calls:[],writes:[],answer:()=>({status:204}),...changes};
  await page.route("**/api/admin/**",async(route:Route)=>{
    const request=route.request(),address=new URL(request.url()),path=address.pathname.replace("/api/admin/","");
    if(path==="auth/me")return route.fulfill({json:server.session});
    if(path==="auth/csrf")return route.fulfill({json:{token:"synthetic-csrf"}});
    if(request.method()==="POST"){
      expect(request.headers()["x-csrf-token"]).toBe("synthetic-csrf");
      const body=request.postDataJSON();
      server.writes.push({path,body});
      const answer=server.answer(path,body);
      return route.fulfill(answer.json===undefined?{status:answer.status}:{status:answer.status,json:answer.json});
    }
    server.calls.push(path+address.search);
    if(path==="email/webhooks")return route.fulfill({json:server.hooks});
    if(path===`email/webhooks/${hook}/deliveries`)
      return route.fulfill({json:server.pages[address.search]??{items:[],next:null}});
    if(path.startsWith("organizations/current/audit"))return route.fulfill({json:server.pages.audit??[]});
    return route.fulfill({status:404});
  });
  await page.goto("/");
  return server;
}
const stored=(page:Page)=>page.evaluate(()=>JSON.stringify([localStorage,sessionStorage])+location.href);

test("the section is offered only where the installation has webhooks",async({page})=>{
  await portal(page,{session:{...identity,webhooks:undefined}});
  await expect(button(page,"API keys section")).toBeVisible();
  await expect(button(page,"Webhooks section")).toHaveCount(0);
});

test("a new webhook shows its signing secret once and never stores it",async({page})=>{
  const server=await portal(page,{answer:()=>{
    server.hooks=[endpoint({state:"pending",includeRecipient:true,types:["email.bounced","email.complained"]})];
    return {status:201,json:{id:hook,secret}};
  }});
  await section(page,"Webhooks section");
  await expect(text(page,"No webhooks yet.")).toBeVisible();
  await button(page,"New webhook").click();
  await page.getByLabel("Address that receives notifications (HTTPS)",{exact:true}).fill(url);
  await button(page,"Bounced (email.bounced)").click();
  await button(page,"Spam complaint (email.complained)").click();
  await button(page,"Include the recipient's email address").click();
  await button(page,"Add webhook").click();
  await expect(text(page,secret)).toBeVisible();
  expect(server.writes).toEqual([{path:"email/webhooks",
    body:{url,types:["email.bounced","email.complained"],includeRecipient:true}}]);
  expect(await stored(page)).not.toContain("whsec_");
  await button(page,"Hide credential permanently").click();
  await expect(text(page,secret)).toHaveCount(0);
  await button(page,"Refresh webhooks").click();
  await expect(text(page,url)).toBeVisible();
  await expect(text(page,"Not active yet: send a test. It becomes active when your application answers with success.")).toBeVisible();
  await expect(text(page,"Events: Bounced (email.bounced), Spam complaint (email.complained)")).toBeVisible();
  await expect(text(page,"Recipient address: included")).toBeVisible();
});

test("all events are sent unless some are chosen",async({page})=>{
  const server=await portal(page,{answer:()=>({status:201,json:{id:hook,secret}})});
  await section(page,"Webhooks section");
  await button(page,"New webhook").click();
  await page.getByLabel("Address that receives notifications (HTTPS)",{exact:true}).fill(url);
  await expect(button(page,"All events")).toHaveAttribute("aria-pressed","true");
  await button(page,"Add webhook").click();
  await expect(text(page,secret)).toBeVisible();
  expect(server.writes[0].body).toEqual({url,types:null,includeRecipient:false});
  // Leaving the section forgets the secret.
  await section(page,"API keys section");
  await section(page,"Webhooks section");
  await expect(text(page,secret)).toHaveCount(0);
});

test("a test is sent and the webhook becomes active",async({page})=>{
  const server=await portal(page,{hooks:[endpoint({state:"pending"})],answer:()=>{
    server.hooks=[endpoint({lastSuccessAt:"2026-12-27T10:00:00Z",lastStatus:204})];
    return {status:202};
  }});
  await section(page,"Webhooks section");
  await button(page,"Send test").click();
  await expect(text(page,"Active")).toBeVisible();
  await expect(page.getByText("Test queued. Refresh in a moment to see the result.",{exact:true})).toBeVisible();
  await expect(page.getByText("Last successful delivery:",{exact:false})).toBeVisible();
  expect(server.writes).toEqual([{path:`email/webhooks/${hook}/test`,body:{}}]);
});

test("the address is changed, the secret rotated, and the webhook turned off and deleted after confirming",async({page})=>{
  const server=await portal(page,{hooks:[endpoint({version:3})],answer:path=>{
    if(path.endsWith("/rotate-secret")){server.hooks=[endpoint({version:5,previousSecretExpiresAt:"2026-12-29T09:00:00Z"})];return {status:200,json:{secret:nextSecret}};}
    if(path.endsWith("/enabled"))server.hooks=[endpoint({version:6,state:"disabled",disabledReason:"administrator"})];
    else if(path.endsWith("/delete"))server.hooks=[];
    else server.hooks=[endpoint({version:4,url:url+"/next",state:"pending"})];
    return {status:204};
  }});
  await section(page,"Webhooks section");
  await button(page,"Edit").click();
  await page.getByLabel("Address that receives notifications (HTTPS)",{exact:true}).fill(url+"/next");
  await button(page,"Save changes").click();
  await expect(text(page,url+"/next")).toBeVisible();

  await button(page,"Change secret").click();
  await page.getByLabel("Keep the old secret valid for (hours, 0–168)",{exact:true}).fill("48");
  await button(page,"Confirm new secret").click();
  await expect(text(page,nextSecret)).toBeVisible();
  expect(await stored(page)).not.toContain("whsec_");
  await button(page,"Hide credential permanently").click();
  await button(page,"Refresh webhooks").click();
  await expect(page.getByText("The previous secret also signs until",{exact:false})).toBeVisible();

  await button(page,"Turn off").click();
  await expect(page.getByText("Notifications waiting to be sent are cancelled.",{exact:false})).toBeVisible();
  await button(page,"Confirm turning off").click();
  await expect(text(page,"Turned off by an administrator.")).toBeVisible();

  await button(page,"Delete webhook").click();
  await button(page,"Confirm deletion").click();
  await expect(text(page,"No webhooks yet.")).toBeVisible();
  expect(server.writes).toEqual([
    {path:`email/webhooks/${hook}`,body:{url:url+"/next",types:null,includeRecipient:false,expectedVersion:3}},
    {path:`email/webhooks/${hook}/rotate-secret`,body:{overlapHours:48,expectedVersion:4}},
    {path:`email/webhooks/${hook}/enabled`,body:{enabled:false,expectedVersion:5}},
    {path:`email/webhooks/${hook}/delete`,body:{expectedVersion:6}}]);
});

test("why a webhook was turned off is said, and it can be turned on again",async({page})=>{
  const server=await portal(page,{hooks:[endpoint({state:"disabled",disabledReason:"failing",version:2,
    lastFailureAt:"2026-12-27T07:00:00Z",lastFailure:"status",lastStatus:500})]});
  await section(page,"Webhooks section");
  await expect(text(page,"Turned off because deliveries kept failing for 5 days.")).toBeVisible();
  await expect(page.getByText("Answered with an error (HTTP 500)",{exact:false})).toBeVisible();
  await expect(button(page,"Send test")).toHaveCount(0);
  await button(page,"Turn on").click();
  await expect(text(page,"Turned on. Send a test to activate it.")).toBeVisible();
  expect(server.writes).toEqual([{path:`email/webhooks/${hook}/enabled`,body:{enabled:true,expectedVersion:2}}]);
});

test("deliveries show their attempts and are sent again one by one or by period",async({page})=>{
  const server=await portal(page,{hooks:[endpoint()],
    pages:{"?limit=50":{items:[sent()],next:delivery},
      [`?limit=50&before=${delivery}`]:{items:[sent({id:older,type:"webhook.test",state:"succeeded",attempts:1,history:[]})],next:null},
      "?limit=50&state=failed":{items:[sent()],next:null}},
    answer:path=>path.endsWith("/replay")?{status:202,json:{queued:12}}:{status:202}});
  await section(page,"Webhooks section");
  await button(page,"Deliveries").click();
  await expect(text(page,"Bounced (email.bounced) · Not delivered")).toBeVisible();
  await expect(page.getByText("Attempt 1",{exact:false})).toContainText("Answered with an error (HTTP 500)");
  await expect(page.getByText("Attempt 2",{exact:false})).toContainText("No answer in time");
  await button(page,"Older deliveries").click();
  await expect(text(page,"Test · Delivered")).toBeVisible();
  // A test is not sent again.
  await expect(button(page,"Send again")).toHaveCount(0);
  await button(page,"Not delivered").click();
  await button(page,"Send again").click();
  await expect(text(page,"Queued to be sent again.")).toBeVisible();

  const before=Date.now();
  await button(page,"Last 24 hours").click();
  await expect(text(page,"Events queued to be sent again: 12")).toBeVisible();
  expect(server.writes[0]).toEqual({path:`email/webhooks/${hook}/deliveries/${delivery}/redeliver`,body:{}});
  const {from,to}=server.writes[1].body as {from:string;to:string};
  expect(server.writes[1].path).toBe(`email/webhooks/${hook}/replay`);
  expect(Date.parse(to)-Date.parse(from)).toBe(24*3600_000);
  expect(Math.abs(Date.parse(to)-before)).toBeLessThan(60_000);

  await page.getByLabel("From (year-month-day hour:minute)",{exact:true}).fill("2026-12-26 08:00");
  await page.getByLabel("To (year-month-day hour:minute)",{exact:true}).fill("2026-12-26 09:30");
  await button(page,"Send events of this period").click();
  await expect.poll(()=>server.writes.length).toBe(3);
  const period=server.writes[2].body as {from:string;to:string};
  expect(Date.parse(period.to)-Date.parse(period.from)).toBe(90*60_000);
});

test("a refused address is explained in plain words",async({page})=>{
  await portal(page,{answer:()=>({status:400,json:{code:"webhook_url_not_allowed"}})});
  await section(page,"Webhooks section");
  await button(page,"New webhook").click();
  await page.getByLabel("Address that receives notifications (HTTPS)",{exact:true}).fill("https://internal.example.com/");
  await button(page,"Add webhook").click();
  await expect(page.getByRole("alert").filter({hasText:"This address is not allowed."})).toBeVisible();
});

test("a replay past what a day allows is explained in plain words, in English and in Italian",async({page})=>{
  await portal(page,{hooks:[endpoint()],answer:()=>({status:429,json:{code:"replay_quota_exceeded"}})});
  await section(page,"Webhooks section");
  await button(page,"Deliveries").click();
  await button(page,"Last 24 hours").click();
  await expect(page.getByRole("alert").filter({hasText:"at most 50,000 notifications in 24 hours"})).toBeVisible();
  await button(page,"Italiano").click();
  await button(page,"Ultime 24 ore").click();
  await expect(page.getByRole("alert").filter({hasText:"al massimo 50.000 notifiche"})).toBeVisible();
});

test("the section speaks Italian",async({page})=>{
  await portal(page,{hooks:[endpoint({state:"disabled",disabledReason:"gone"})]});
  await section(page,"Webhooks section");
  await expect(text(page,url)).toBeVisible();
  await button(page,"Italiano").click();
  await expect(text(page,"Disattivato perché l’indirizzo ha risposto che non esiste più (410).")).toBeVisible();
  await expect(button(page,"Nuovo webhook")).toBeVisible();
  await expect(button(page,"Riattiva")).toBeVisible();
});

test("the audit names the service when it turned a webhook off by itself",async({page})=>{
  await portal(page,{pages:{audit:[{id:delivery,tenantId,actorTenantId:null,actorAdministratorId:null,targetAdministratorId:null,
    action:"webhook.disabled_automatically",occurredAt:"2026-12-27T08:00:00Z"}]}});
  await section(page,"Audit section");
  await expect(text(page,"Webhook turned off by the service")).toBeVisible();
  await button(page,"Show event details").click();
  await expect(text(page,"Done by: the service itself")).toBeVisible();
});
