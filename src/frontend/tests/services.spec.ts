import {test,expect,Page,Route} from "@playwright/test";

const tenantId="22222222-2222-4222-8222-222222222222",me="11111111-1111-4111-8111-111111111111",at="2026-12-01T00:00:00Z";
const id=(x:string)=>x.repeat(8)+"-"+x.repeat(4)+"-4"+x.repeat(3)+"-8"+x.repeat(3)+"-"+x.repeat(12);
const main=id("a"),app=id("b"),old=id("c"),added=id("d");
const identity={id:me,tenantId,username:"owner",mustChangePassword:false,isPlatformAdministrator:false};
const button=(page:Page,name:string)=>page.getByRole("button",{name,exact:true});
const group=(page:Page,name:string)=>page.getByRole("group",{name,exact:true});
const chip=(page:Page,groupName:string,name:string)=>group(page,groupName).getByRole("button",{name,exact:true});
const section=async(page:Page,name:string)=>button(page,name+" section").click();

interface Area {id:string;name:string;isDefault:boolean;archived:boolean;version:number;domains:number;senders:number;apiKeys:number;mailboxes:number}
const area=(x:string,name:string,extra:Partial<Area>={}):Area=>({id:x,name,isDefault:false,archived:false,version:0,domains:1,senders:1,
  apiKeys:1,mailboxes:1,...extra});
const all=[area(main,"Main",{isDefault:true}),area(app,"App",{apiKeys:2}),area(old,"Old",{archived:true,version:3})];

const domain=(x:string,name:string,serviceId:string)=>({id:x,name,txtName:"_rystem-verification."+name,txtValue:"proof",verified:true,
  verifiedUntil:null,claimed:true,enabled:true,serviceId});
const sender=(x:string,address:string,serviceId:string)=>({id:x,domainId:x,address,enabled:true,version:0,displayName:null,profileVersion:0,serviceId});
const senderGroup=(x:string,name:string,serviceId:string)=>({id:x,name,enabled:true,version:0,senderIds:[],serviceId});
const key=(x:string,name:string,serviceId:string)=>({id:x,name,createdAt:at,expiresAt:"2099-01-01T00:00:00Z",revokedAt:null,replacedBy:null,
  grants:[{action:"email.send",target:"sender",targetId:x}],serviceId});
const template=(x:string,name:string,serviceId:string)=>({id:x,name,currentVersion:null,draftVersion:null,archived:false,revision:1,serviceId});
const box=(x:string,address:string,serviceId:string)=>({id:x,kind:"shared",address,displayName:address,ownerUserId:null,enabled:true,hold:false,
  usedBytes:0,quotaBytes:1000,messages:0,quotaMessages:10,retentionDays:null,serviceId});
const alias=(x:string,address:string,serviceId:string,mailboxIds:string[])=>({id:x,address,enabled:true,mailboxIds,serviceId});
const mailDomain=(domainId:string,name:string,serviceId:string)=>({domainId,name,verified:true,state:"disabled",postmasterMailboxId:null,
  catchAllMailboxId:null,mxCheckedAt:null,serviceId});
const message=(x:string,subject:string,serviceId:string)=>({id:x,createdAt:at,origin:"api_key",state:"pending",failure:null,from:"a@"+subject+".test",
  subject,retained:true,recipients:[],deliveries:[],serviceId});

interface Server {areas:Area[];writes:{path:string;body:any}[];reads:string[];refuse:Record<string,{status:number;code:string}>}
async function portal(page:Page,areas:Area[]=all):Promise<Server>{
  const server:Server={areas:areas.map(x=>({...x})),writes:[],reads:[],refuse:{}};
  const data:Record<string,any[]>={
    "email/domains":[domain(id("1"),"shop.test",main),domain(id("2"),"app.test",app)],
    "email/senders":[sender(id("1"),"sales@shop.test",main),sender(id("2"),"news@app.test",app)],
    "email/sender-groups":[senderGroup(id("1"),"Shop team",main),senderGroup(id("2"),"App team",app)],
    "email/api-keys":[key(id("1"),"Shop key",main),key(id("2"),"App key",app)],
    "email/templates":[template(id("1"),"Shop welcome",main),template(id("2"),"App welcome",app)],
    "mail/mailboxes":[box(id("1"),"info@shop.test",main),box(id("2"),"help@app.test",app)],
    "mail/aliases":[alias(id("3"),"all@shop.test",main,[id("1")])],
    "mail/domains":[mailDomain(id("1"),"shop.test",main),mailDomain(id("2"),"app.test",app)],
    "mail/users":[],
    "email/messages":[message(id("1"),"shop",main),message(id("2"),"app",app)]};
  await page.route("**/api/admin/**",async(route:Route)=>{
    const request=route.request(),url=new URL(request.url()),path=url.pathname.replace("/api/admin/",""),json=(value:unknown,status=200)=>route.fulfill({status,json:value});
    if(path==="auth/me")return json(identity);
    if(path==="auth/csrf")return json({token:"synthetic-csrf"});
    if(request.method()==="POST"){
      expect(request.headers()["x-csrf-token"]).toBe("synthetic-csrf");
      const body=request.postDataJSON();
      server.writes.push({path,body});
      const refusal=server.refuse[path];
      if(refusal)return json({code:refusal.code},refusal.status);
      const found=path.match(/^organizations\/current\/services(?:\/([^/]+)\/(rename|archive|restore))?$/);
      if(found){
        const [,target,change]=found;
        if(!target){const made=area(added,body.name,{domains:0,senders:0,apiKeys:0,mailboxes:0});server.areas.push(made);return json(made,201);}
        const changed=server.areas.find(x=>x.id===target)!;
        if(change==="rename")changed.name=body.name;else changed.archived=change==="archive";
        changed.version++;
        return json(changed);
      }
      if(path==="email/domains")return route.fulfill({status:201,json:data[path][0]});
      if(path==="email/sender-groups")return json(senderGroup(added,body.name,body.serviceId??main),201);
      if(path==="email/api-keys")return json({key:{...key(added,body.name,app),grants:body.grants},secret:"rystem_v1_"+added.replace(/-/g,"")+"."+"0".repeat(64)},201);
      if(path==="email/templates")return json({code:"limit_reached"},409);
      return route.fulfill({status:204});
    }
    server.reads.push(path+url.search);
    if(path==="organizations/current/services")return json(server.areas);
    const service=url.searchParams.get("serviceId"),listed=data[path];
    if(!listed)return route.fulfill({status:404});
    const items=service?listed.filter(x=>x.serviceId===service):listed;
    if(path==="email/messages")return json({items,next:null});
    if(path==="mail/domains")return json({mxHost:"mx.platform.test",domains:items});
    if(path.startsWith("mail/"))return json({[path.slice(5)]:items});
    return json(items);
  });
  await page.goto("/");
  await expect.poll(()=>server.reads).toContain("organizations/current/services");
  return server;
}

test("with one service the portal is as it was: no choice, no labels and no service in any request",async({page})=>{
  const server=await portal(page,[all[0]]);
  await section(page,"Domains");
  await expect(page.getByText("shop.test",{exact:true})).toBeVisible();
  await expect(group(page,"Service")).toHaveCount(0);
  await expect(page.getByText("Service: ",{exact:false})).toHaveCount(0);
  await page.getByLabel("Domain name",{exact:true}).fill("new.test");
  await button(page,"Register domain").click();
  await expect.poll(()=>server.writes).toEqual([{path:"email/domains",body:{name:"new.test"}}]);
  expect(server.reads.filter(x=>x.includes("serviceId"))).toEqual([]);
});

test("the choice of a service narrows the lists and new things go into it",async({page})=>{
  const server=await portal(page);
  await section(page,"Domains");
  // All of them, each saying whose it is.
  await expect(page.getByTestId("domain-"+id("1")).getByText("Service: Main",{exact:true})).toBeVisible();
  await expect(page.getByTestId("domain-"+id("2")).getByText("Service: App",{exact:true})).toBeVisible();
  // Adding asks which one, among those that are not archived.
  await page.getByLabel("Domain name",{exact:true}).fill("new.test");
  await expect(button(page,"Register domain")).toBeDisabled();
  await expect(chip(page,"For which service?","Old")).toHaveCount(0);
  await chip(page,"For which service?","App").click();
  await button(page,"Register domain").click();
  await expect.poll(()=>server.writes).toEqual([{path:"email/domains",body:{name:"new.test",serviceId:app}}]);

  await chip(page,"Service","App").click();
  await expect(page.getByText("app.test",{exact:true})).toBeVisible();
  await expect(page.getByText("shop.test",{exact:true})).toHaveCount(0);
  await expect(page.getByText("Service: App",{exact:true})).toHaveCount(0);
  await expect(group(page,"For which service?")).toHaveCount(0);
  expect(server.reads).toContain("email/domains?limit=100&serviceId="+app);
  await page.getByLabel("Domain name",{exact:true}).fill("second.test");
  await button(page,"Register domain").click();
  await expect.poll(()=>server.writes.at(-1)).toEqual({path:"email/domains",body:{name:"second.test",serviceId:app}});

  // The choice stays from one section to the next, and sections of the whole organization have none.
  await section(page,"Senders");
  await expect(page.getByText("news@app.test",{exact:true})).toBeVisible();
  await expect(page.getByText("sales@shop.test",{exact:true})).toHaveCount(0);
  await expect(chip(page,"Service","App")).toHaveAttribute("aria-pressed","true");
  await section(page,"Membership");
  await expect(group(page,"Service")).toHaveCount(0);
});

test("an archived service can be looked at and takes nothing new",async({page})=>{
  const server=await portal(page);
  await section(page,"Domains");
  await chip(page,"Service","Old (archived)").click();
  await expect(page.getByText("This service is archived: nothing new can be added to it.",{exact:true})).toBeVisible();
  await page.getByLabel("Domain name",{exact:true}).fill("new.test");
  await expect(button(page,"Register domain")).toBeDisabled();
  await section(page,"API keys");
  await expect(button(page,"New API key")).toBeDisabled();
  expect(server.writes).toEqual([]);
});

test("a key is made for one service: its senders and groups only",async({page})=>{
  const server=await portal(page);
  await section(page,"API keys");
  await expect(page.getByText("Service: App",{exact:true})).toBeVisible();
  await button(page,"New API key").click();
  await expect(button(page,"news@app.test")).toHaveCount(0);
  await chip(page,"For which service?","App").click();
  await expect(button(page,"news@app.test")).toBeVisible();
  await expect(button(page,"sales@shop.test")).toHaveCount(0);
  await expect(button(page,"Shop team")).toHaveCount(0);
  expect(server.reads).toContain("email/senders?limit=50&serviceId="+app);
  await button(page,"news@app.test").click();
  // Another service: what was chosen for the first is dropped.
  await chip(page,"For which service?","Main").click();
  await expect(button(page,"sales@shop.test")).toBeVisible();
  await expect(page.getByText("Selected grants: 0",{exact:true})).toBeVisible();
  await chip(page,"For which service?","App").click();
  await button(page,"news@app.test").click();
  await page.getByLabel("Key name",{exact:true}).fill("Backend");
  await button(page,"Issue key").click();
  await expect.poll(()=>server.writes).toEqual([{path:"email/api-keys",body:{name:"Backend",lifetimeDays:30,
    grants:[{action:"email.send",target:"sender",targetId:id("2")}]}}]);
});

test("a group takes senders of its own service only",async({page})=>{
  await portal(page);
  await section(page,"Sender groups");
  await button(page,"news@app.test · App").click();
  const cards=page.getByRole("main");
  await expect(cards.getByRole("button",{name:"Add selected sender",exact:true}).nth(0)).toBeDisabled();
  await expect(cards.getByRole("button",{name:"Add selected sender",exact:true}).nth(1)).toBeEnabled();
});

test("mailbox targets are those of the address's service",async({page})=>{
  await portal(page);
  await section(page,"Aliases");
  await chip(page,"Domain","app.test · App").click();
  await expect(page.getByTestId("alias-form").getByRole("button",{name:"help@app.test",exact:true})).toBeVisible();
  await expect(page.getByTestId("alias-form").getByRole("button",{name:"info@shop.test",exact:true})).toHaveCount(0);
  await section(page,"Receiving domains");
  const shop=page.getByTestId("mail-domain-shop.test");
  await expect(shop.getByRole("button",{name:"info@shop.test",exact:true})).toBeVisible();
  await expect(shop.getByRole("button",{name:"help@app.test",exact:true})).toHaveCount(0);
});

test("messages, templates, mailboxes and groups of one service",async({page})=>{
  const server=await portal(page);
  await section(page,"Messages");
  await expect(page.getByText("Service: App",{exact:true})).toBeVisible();
  await chip(page,"Service","App").click();
  await expect(page.getByText("Service: App",{exact:true})).toHaveCount(0);
  await expect(page.getByTestId("message-"+id("2"))).toBeVisible();
  await expect(page.getByTestId("message-"+id("1"))).toHaveCount(0);
  await section(page,"Templates");
  await expect(page.getByText("App welcome",{exact:true})).toBeVisible();
  await expect(page.getByText("Shop welcome",{exact:true})).toHaveCount(0);
  await page.getByLabel("Template name",{exact:true}).fill("Order");
  await button(page,"Create template").click();
  await expect.poll(()=>server.writes).toEqual([{path:"email/templates",body:{name:"Order",serviceId:app}}]);
  await section(page,"Mailboxes");
  await expect(page.getByText("help@app.test",{exact:true})).toBeVisible();
  await expect(page.getByText("info@shop.test",{exact:true})).toHaveCount(0);
  await section(page,"Sender groups");
  await page.getByLabel("Group name",{exact:true}).fill("Ops");
  await button(page,"Create group").click();
  await expect.poll(()=>server.writes.at(-1)).toEqual({path:"email/sender-groups",body:{name:"Ops",serviceId:app}});
});

test("services are added, renamed, archived with a warning and restored",async({page})=>{
  const server=await portal(page,[all[0]]);
  await section(page,"Services");
  await expect(page.getByRole("heading",{level:1})).toHaveText("Services");
  const first=page.getByTestId("service-"+main);
  await expect(first.getByText("First service: it can't be archived.",{exact:true})).toBeVisible();
  await expect(first.getByRole("button",{name:"Archive",exact:true})).toHaveCount(0);
  await expect(first.getByText("Domains: 1 · Senders: 1 · Active API keys: 1 · Mailboxes: 1",{exact:true})).toBeVisible();
  await page.getByLabel("Service name",{exact:true}).fill("  Shop app  ");
  await button(page,"Add service").click();
  const made=page.getByTestId("service-"+added);
  await expect(made.getByText("Shop app",{exact:true})).toBeVisible();
  expect(server.writes.at(-1)).toEqual({path:"organizations/current/services",body:{name:"Shop app"}});

  await made.getByRole("button",{name:"Rename",exact:true}).click();
  await made.getByLabel("New name",{exact:true}).fill("Store");
  await made.getByRole("button",{name:"Save name",exact:true}).click();
  await expect(made.getByText("Store",{exact:true})).toBeVisible();
  expect(server.writes.at(-1)).toEqual({path:`organizations/current/services/${added}/rename`,body:{name:"Store",version:0}});

  await made.getByRole("button",{name:"Archive",exact:true}).click();
  await expect(made.getByText("Nothing is deleted",{exact:false})).toBeVisible();
  await expect(made.getByText("Active API keys: 0",{exact:false}).first()).toBeVisible();
  await made.getByRole("button",{name:"Archive service",exact:true}).click();
  await expect(made.getByText("Archived",{exact:true})).toBeVisible();
  expect(server.writes.at(-1)).toEqual({path:`organizations/current/services/${added}/archive`,body:{version:1}});

  await made.getByRole("button",{name:"Restore",exact:true}).click();
  await expect(made.getByText("Archived",{exact:true})).toHaveCount(0);
  expect(server.writes.at(-1)).toEqual({path:`organizations/current/services/${added}/restore`,body:{version:2}});
  // The new service is offered at once where there was none to choose.
  await section(page,"Domains");
  await expect(chip(page,"Service","Store")).toBeVisible();
});

test("a refused service change says why, in Italian too",async({page})=>{
  const server=await portal(page);
  await button(page,"Italiano").click();
  await button(page,"Sezione servizi").click();
  server.refuse["organizations/current/services"]={status:409,code:"already_exists"};
  await page.getByLabel("Nome del servizio",{exact:true}).fill("App");
  await button(page,"Aggiungi servizio").click();
  await expect(page.getByRole("alert")).toBeVisible();
  await button(page,"Sezione domini").click();
  await expect(chip(page,"Servizio","Tutti i servizi")).toHaveAttribute("aria-pressed","true");
  await expect(chip(page,"Servizio","Old (archiviato)")).toBeVisible();
  await expect(page.getByText("Servizio: App",{exact:true})).toBeVisible();
  server.refuse["email/domains"]={status:409,code:"service_archived"};
  await page.getByLabel("Nome dominio",{exact:true}).fill("new.test");
  await chip(page,"Per quale servizio?","App").click();
  await button(page,"Registra dominio").click();
  await expect(page.getByRole("alert")).toHaveText("Il servizio è archiviato: non si può aggiungere né inviare nulla. Ripristinalo da Servizi.");
});

const meter={meter:"email",tagCode:"email_sent",allowance:null,reportedUnits:12,pendingUnits:5};
const usage=(serviceId:string,name:string,units:number,archived=false)=>({serviceId,name,archived,meter:"email",units});
const subscription={subscriptionId:"sub-1",state:"active",planId:"business",seats:null,isTest:false,isFreeTrial:false,termStart:null,
  termEnd:null,statusCheckedAt:at,statusError:null,meters:[meter],billed:true,usageReadAt:at,reports:[],
  days:[{date:"2026-12-25",tags:[{meter:"email",tagCode:"email_sent",quantity:15,includedQuantity:null,billableQuantity:null,ratedPau:30}],
    usageEvent:{quantity:124,dimension:"agic-pau",status:"accepted",feePau:93.5483871}}],
  services:[usage(main,"Main",10),usage(app,"App",7),usage(old,"Old",0,true)],
  fee:{accrual:"upfront_subscription_month",monthlyPau:2900,accruedPau:0,periodStart:"2026-12-15T00:00:00+00:00",periodEnd:"2027-01-15T00:00:00+00:00"}};
async function subscribed(page:Page,changes:object={}){
  await page.route("**/api/admin/**",route=>{
    const path=new URL(route.request().url()).pathname.replace("/api/admin/","");
    if(path==="auth/me")return route.fulfill({json:{...identity,marketplace:{subscription:true}}});
    if(path==="marketplace/subscription")return route.fulfill({json:{...subscription,...changes}});
    return route.fulfill({status:404});
  });
  await page.goto("/");
  await section(page,"Subscription");
}

test("the subscription shows each service's emails, without a cost, and the fee as the billing service gave it",async({page})=>{
  await subscribed(page);
  const byService=page.getByTestId("usage-by-service");
  await expect(byService.getByText("Main: 10",{exact:true})).toBeVisible();
  await expect(byService.getByText("App: 7",{exact:true})).toBeVisible();
  await expect(byService.getByText("Old (archived): 0",{exact:true})).toBeVisible();
  await expect(byService.getByText("Included emails are shared by all services. Cost is for the whole subscription.",{exact:true})).toBeVisible();
  await expect(byService.getByText("PAU",{exact:false})).toHaveCount(0);
  const fee=page.getByTestId("subscription-fee");
  for(const text of ["Monthly fee: 2,900 PAU","Charged so far in this period: 0 PAU","Fee period: 12/15/2026 – 1/15/2027",
    "The whole fee is charged at the start of each subscription month."])
    await expect(fee.getByText(text,{exact:true})).toBeVisible();
  await expect(page.getByText("Fee for this day: 93.5483871 PAU",{exact:true})).toBeVisible();
  await button(page,"Italiano").click();
  for(const text of ["Canone mensile: 2.900 PAU","Addebitato finora nel periodo: 0 PAU","Canone di questo giorno: 93,5483871 PAU"])
    await expect(page.getByText(text,{exact:true})).toBeVisible();
  await expect(byService.getByText("Email per servizio",{exact:true})).toBeVisible();
});

test("an older billing service gives no fee and one service needs no split",async({page})=>{
  await subscribed(page,{fee:undefined,services:[usage(main,"Main",17)],
    days:[{date:"2026-12-25",tags:[],usageEvent:{quantity:124,dimension:"agic-pau",status:"accepted"}}]});
  await expect(page.getByText("Reported to Microsoft for this day: 124 PAU",{exact:false})).toBeVisible();
  await expect(page.getByTestId("usage-by-service")).toHaveCount(0);
  await expect(page.getByTestId("subscription-fee")).toHaveCount(0);
  await expect(page.getByText("Fee",{exact:false})).toHaveCount(0);
});

test("a test subscription says its fee is not charged",async({page})=>{
  await subscribed(page,{billed:false,fee:{accrual:"daily_prorated",monthlyPau:2900,accruedPau:0}});
  const fee=page.getByTestId("subscription-fee");
  await expect(fee.getByText("Monthly fee: 2,900 PAU",{exact:true})).toBeVisible();
  await expect(fee.getByText("The fee is charged day by day.",{exact:true})).toBeVisible();
  await expect(fee.getByText("Test or trial: this fee is not charged.",{exact:true})).toBeVisible();
  await expect(fee.getByText("Fee period",{exact:false})).toHaveCount(0);
});
