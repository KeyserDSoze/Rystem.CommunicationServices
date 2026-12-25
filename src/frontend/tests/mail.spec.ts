import {test,expect,Page} from "@playwright/test";
import {dkimValue,dmarcValue,mockApi,openSetup,published,spfValue,txtValue} from "./dns-mock";

const tenantId="22222222-2222-4222-8222-222222222222",domainId="33333333-3333-4333-8333-333333333333",
  annaId="44444444-4444-4444-8444-444444444444",bobId="55555555-5555-4555-8555-555555555555",
  boxId="66666666-6666-4666-8666-666666666666",aliasId="77777777-7777-4777-8777-777777777777",newId="88888888-8888-4888-8888-888888888888";

const box=(over:Record<string,unknown>={})=>({id:boxId,kind:"shared",address:"info@example.test",displayName:"Information",ownerUserId:null,
  enabled:true,hold:false,usedBytes:2048,quotaBytes:1073741824,messages:2,quotaMessages:1000,retentionDays:null,...over});

async function server(page:Page,state:{boxes?:object[];domainState?:string;aliases?:object[];users?:object[];off?:boolean;
  refuse?:Record<string,{status:number;code:string}>}={}){
  const posts:{path:string;body:unknown}[]=[];
  const data={boxes:state.boxes??[],domainState:state.domainState??"disabled",postmaster:null as string|null,catchAll:null as string|null,
    aliases:state.aliases??[],users:state.users??[],
    settings:{malwareScanRequired:true,maxMessageBytes:26214400,dmarcRejectToJunk:false,allowedSenders:[] as string[],blockedSenders:[] as string[],
      defaultQuotaBytes:10737418240,defaultQuotaMessages:1000000,trashJunkDays:30,retentionDays:null as number|null,acceptPerMinute:200,version:0}};
  await page.route("**/api/admin/**",async route=>{
    const request=route.request(),path=new URL(request.url()).pathname;
    if(path.endsWith("/auth/me"))return route.fulfill({json:{id:annaId,tenantId,username:"tenant",mustChangePassword:false,isPlatformAdministrator:false}});
    if(path.endsWith("/auth/csrf"))return route.fulfill({json:{token:"synthetic-csrf"}});
    if(!path.startsWith("/api/admin/mail"))return route.fulfill({json:[]});
    if(state.off)return route.fulfill({status:404});
    const name=path.slice("/api/admin/mail/".length);
    if(request.method()==="POST"){
      expect(request.headers()["x-csrf-token"]).toBe("synthetic-csrf");
      const body=request.postDataJSON();posts.push({path:name,body});
      const refusal=state.refuse?.[name];
      if(refusal){delete state.refuse![name];return route.fulfill({status:refusal.status,json:{code:refusal.code}});}
      if(name===`domains/${domainId}/enable`){data.domainState="pending_mx";data.postmaster=body.postmasterMailboxId;}
      if(name===`domains/${domainId}/check`)data.domainState="active";
      if(name===`domains/${domainId}/disable`)data.domainState="disabled";
      if(name===`domains/${domainId}/catch-all`)data.catchAll=body.mailboxId;
      if(name==="mailboxes"){data.boxes=[...data.boxes,box({id:newId,kind:body.kind,address:body.localPart+"@example.test",displayName:body.displayName,
        ownerUserId:body.ownerUserId,messages:0,usedBytes:0,quotaBytes:body.quotaBytes??10737418240})];return route.fulfill({status:201,json:{id:newId}});}
      if(name==="aliases"){data.aliases=[...data.aliases,{id:aliasId,address:body.localPart+"@example.test",enabled:true,mailboxIds:body.mailboxIds}];
        return route.fulfill({status:201,json:{id:aliasId}});}
      if(name===`aliases/${aliasId}/delete`)data.aliases=[];
      if(name==="users"){data.users=[...data.users,{id:newId,login:body.login,displayName:body.displayName,enabled:true}];return route.fulfill({status:201,json:{id:newId}});}
      if(name==="settings")data.settings={...body,version:body.version+1};
      return route.fulfill({status:204});
    }
    if(name==="domains")return route.fulfill({json:{mxHost:"mx.platform.test",domains:[{domainId,name:"example.test",verified:true,state:data.domainState,
      postmasterMailboxId:data.postmaster,catchAllMailboxId:data.catchAll,mxCheckedAt:null}]}});
    if(name==="mailboxes")return route.fulfill({json:{mailboxes:data.boxes}});
    if(name===`mailboxes/${boxId}`)return route.fulfill({json:{mailbox:data.boxes[0],grants:[{userId:bobId,read:true,write:false,sendAs:false}],
      folders:[{folder:"inbox",messages:2,unread:1},{folder:"junk",messages:0,unread:0}],
      recent:[{receivedAt:"2026-05-01T10:00:00Z",size:2048,junk:false,spf:"pass",dkim:"none",dmarc:"pass",scanned:true}]}});
    if(name==="aliases")return route.fulfill({json:{aliases:data.aliases}});
    if(name==="users")return route.fulfill({json:{users:data.users}});
    if(name==="settings")return route.fulfill({json:data.settings});
    return route.fulfill({status:404});
  });
  return posts;
}
const open=async(page:Page,section:string)=>{
  await page.goto("/");
  await page.getByRole("button",{name:section+" section",exact:true}).click();
};
const button=(page:Page,name:string)=>page.getByRole("button",{name,exact:true});
const users=[{id:annaId,login:"anna",displayName:"Anna Rossi",enabled:true},{id:bobId,login:"bob",displayName:"Bob Bianchi",enabled:true}];

test("every mail section says that mailboxes are off when the server has them off",async({page})=>{
  await server(page,{off:true});
  await page.goto("/");
  for(const section of ["Receiving domains","Mailboxes","Aliases","Mailbox users","Receiving settings"]){
    await button(page,section+" section").click();
    await expect(page.getByText("Mailboxes are switched off on this server. Ask the platform operator to enable them.",{exact:true})).toBeVisible();
  }
});

test("a shared mailbox is created on a verified domain",async({page})=>{
  const posts=await server(page,{users,refuse:{mailboxes:{status:409,code:"mail_address_reserved"}}});
  await open(page,"Mailboxes");
  await expect(page.getByText("No mailboxes.",{exact:true})).toBeVisible();
  await expect(button(page,"example.test ✓")).toHaveAttribute("aria-pressed","true");
  await page.getByLabel("Name before the @",{exact:true}).fill("info");
  await page.getByLabel("Display name",{exact:true}).fill("Information");
  await button(page,"Shared (a team)").click();
  await button(page,"Create mailbox").click();
  await expect(page.getByRole("alert")).toHaveText("This address belonged to a mailbox or alias deleted less than 30 days ago.");
  await button(page,"Use the address of the deleted mailbox anyway").click();
  await expect(page.getByText("info@example.test",{exact:true})).toBeVisible();
  expect(posts.map(x=>x.body)).toEqual([false,true].map(reuseDeletedAddress=>(
    {domainId,localPart:"info",kind:"shared",displayName:"Information",ownerUserId:null,quotaBytes:null,reuseDeletedAddress})));
});

test("a personal mailbox needs an owner",async({page})=>{
  const posts=await server(page,{users});
  await open(page,"Mailboxes");
  await expect(button(page,"example.test ✓")).toHaveAttribute("aria-pressed","true");
  await page.getByLabel("Name before the @",{exact:true}).fill("anna");
  await page.getByLabel("Display name",{exact:true}).fill("Anna");
  await button(page,"Personal (one person)").click();
  await expect(button(page,"Create mailbox")).toBeDisabled();
  await button(page,"Anna Rossi").click();
  await page.getByLabel("Size limit in GB (optional)",{exact:true}).fill("2");
  await button(page,"Create mailbox").click();
  await expect(page.getByText("anna@example.test",{exact:true})).toBeVisible();
  expect(posts[0].body).toEqual({domainId,localPart:"anna",kind:"user",displayName:"Anna",ownerUserId:annaId,quotaBytes:2147483648,reuseDeletedAddress:false});
});

test("receiving is turned on, checked against the MX record and given a catch-all",async({page})=>{
  const posts=await server(page,{boxes:[box()],refuse:{[`domains/${domainId}/check`]:{status:409,code:"mail_mx_not_ready"}}});
  await open(page,"Receiving domains");
  await expect(page.getByText("Not receiving",{exact:true})).toBeVisible();
  await expect(button(page,"Turn on receiving")).toBeDisabled();
  await button(page,"info@example.test").click();
  await button(page,"Turn on receiving").click();
  await expect(page.getByText("Waiting for the MX record",{exact:true})).toBeVisible();
  await expect(page.getByText("mx.platform.test",{exact:true}).first()).toBeVisible();
  await expect(button(page,"Open Domains")).toBeVisible();
  await button(page,"Check the MX record").click();
  await expect(page.getByRole("alert")).toContainText("The MX record does not point only to this platform yet.");
  await button(page,"Check the MX record").click();
  await expect(page.getByText("Receiving",{exact:true})).toBeVisible();
  await button(page,"info@example.test").click();
  await expect(button(page,"info@example.test ✓")).toHaveAttribute("aria-pressed","true");
  await button(page,"Turn off receiving").click();
  await button(page,"Confirm turning off receiving").click();
  await expect(page.getByText("Not receiving",{exact:true})).toBeVisible();
  expect(posts.map(x=>[x.path.split("/").pop(),x.body])).toEqual([["enable",{postmasterMailboxId:boxId}],["check",{}],["check",{}],
    ["catch-all",{mailboxId:boxId}],["disable",{}]]);
});

test("a mailbox shows counts and arrivals, never content, and its access and deletion",async({page})=>{
  const posts=await server(page,{boxes:[box()],users});
  await open(page,"Mailboxes");
  await button(page,"Open info@example.test").click();
  await expect(page.getByText("Content, subjects and senders are private and are not shown to administrators.",{exact:true})).toBeVisible();
  await expect(page.getByText("Inbox: 2 (1 unread)",{exact:true})).toBeVisible();
  await expect(page.getByText(/SPF pass · DKIM none · DMARC pass · Checked for viruses/)).toBeVisible();
  const bob=page.getByTestId("access-"+bobId),anna=page.getByTestId("access-"+annaId);
  await expect(bob.getByRole("button",{name:"Read ✓",exact:true})).toBeVisible();
  await anna.getByRole("button",{name:"Read",exact:true}).click();
  await expect(page.getByText("Saved.",{exact:true})).toBeVisible();
  await button(page,"Legal hold (nothing can be deleted)").click();
  await page.getByLabel("Size limit (GB)",{exact:true}).fill("5");
  await button(page,"Save mailbox").click();
  await button(page,"Delete mailbox").click();
  await button(page,"Confirm deletion").click();
  await expect(button(page,"Create mailbox")).toBeVisible();
  expect(posts).toEqual([
    {path:`mailboxes/${boxId}/access`,body:{userId:annaId,read:true,write:false,sendAs:false}},
    {path:`mailboxes/${boxId}`,body:{displayName:"Information",enabled:true,hold:true,quotaBytes:5368709120,quotaMessages:1000,retentionDays:null,ownerUserId:null}},
    {path:`mailboxes/${boxId}/delete`,body:{}}]);
});

test("aliases and mailbox users are added and removed",async({page})=>{
  const posts=await server(page,{boxes:[box()]});
  await open(page,"Aliases");
  await expect(button(page,"example.test ✓")).toHaveAttribute("aria-pressed","true");
  await page.getByLabel("Name before the @",{exact:true}).fill("sales");
  await expect(button(page,"Create alias")).toBeDisabled();
  await button(page,"info@example.test").click();
  await button(page,"Create alias").click();
  await expect(page.getByText("sales@example.test",{exact:true})).toBeVisible();
  await button(page,"Delete alias").click();
  await button(page,"Confirm alias deletion").click();
  await expect(page.getByText("No aliases.",{exact:true})).toBeVisible();
  await button(page,"Mailbox users section").click();
  await page.getByLabel("User name",{exact:true}).fill("anna");
  await page.getByLabel("Full name",{exact:true}).fill("Anna Rossi");
  await button(page,"Add user").click();
  await expect(page.getByText("Anna Rossi",{exact:true})).toBeVisible();
  expect(posts).toEqual([{path:"aliases",body:{domainId,localPart:"sales",mailboxIds:[boxId],reuseDeletedAddress:false}},
    {path:`aliases/${aliasId}/delete`,body:{}},{path:"users",body:{login:"anna",displayName:"Anna Rossi"}}]);
});

test("receiving settings are saved, and the Italian screen says the same",async({page})=>{
  const posts=await server(page);
  await open(page,"Receiving settings");
  await button(page,"Not required").click();
  await page.getByLabel("Blocked senders (addresses or domains, separated by spaces)",{exact:true}).fill("bad.example  spam@evil.example");
  await page.getByLabel("Largest message accepted (MB)",{exact:true}).fill("10");
  await button(page,"Save receiving settings").click();
  await expect(page.getByText("Receiving settings saved.",{exact:true})).toBeVisible();
  expect(posts[0].body).toEqual({malwareScanRequired:false,maxMessageBytes:10485760,dmarcRejectToJunk:false,allowedSenders:[],
    blockedSenders:["bad.example","spam@evil.example"],defaultQuotaBytes:10737418240,defaultQuotaMessages:1000000,trashJunkDays:30,
    retentionDays:null,acceptPerMinute:200,version:0});
  await button(page,"Italiano").click();
  await expect(button(page,"Salva impostazioni di ricezione")).toBeVisible();
  await expect(page.getByRole("navigation").getByText("Caselle",{exact:true})).toBeVisible();
});

test("the MX record for receiving is shown with the other records and does not hold back sending",async({page})=>{
  const api=mockApi({inbound:true,transport:"direct",key:"active",keyVerified:true,senders:1,
    checks:{ownership:published(txtValue),dkim:published(dkimValue),spf:published(spfValue),dmarc:published(dmarcValue)}});
  await api.attach(page);
  await openSetup(page);
  const card=page.getByTestId("dns-record-inbound");
  await expect(card).toContainText("Receiving mail (MX)");
  await expect(card).toContainText("Needed to receive");
  await expect(card).not.toContainText("Required to send");
  await expect(card.getByText("mx.platform.test",{exact:true})).toBeVisible();
  await expect(page.getByText("Ownership and DKIM are published and a sender exists.",{exact:false})).toBeVisible();
});
