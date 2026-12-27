import {test,expect,Page,Route} from "@playwright/test";

const tenantId="22222222-2222-4222-8222-222222222222",id="11111111-1111-4111-8111-111111111111",other="33333333-3333-4333-8333-333333333333";
const directory="44444444-4444-4444-8444-444444444444",person="55555555-5555-4555-8555-555555555555";
const identity={id,tenantId,username:"owner",mustChangePassword:false,isPlatformAdministrator:false,provider:"password"};
const entra={...identity,username:"maria",provider:"entra",mfaEnrollmentRequired:false,mfaVerified:true,marketplace:{subscription:true}};
const button=(page:Page,name:string)=>page.getByRole("button",{name,exact:true});

interface Server {me:object|null;writes:{path:string;body:unknown}[];offered:boolean;pending:object|null;
  post:(path:string,body:any)=>{status:number;json?:unknown};get:(path:string)=>unknown}
async function portal(page:Page,changes:Partial<Server>={},address="/"):Promise<Server>{
  const server:Server={me:null,writes:[],offered:true,pending:null,post:()=>({status:204}),get:()=>undefined,...changes};
  await page.route("**/api/admin/**",async(route:Route)=>{
    const request=route.request(),path=new URL(request.url()).pathname.replace("/api/admin/","");
    if(path==="auth/me")return server.me?route.fulfill({json:server.me}):route.fulfill({status:401,json:{code:"unauthorized"}});
    if(path==="auth/csrf")return route.fulfill({json:{token:"synthetic-csrf"}});
    if(path==="auth/entra")return route.fulfill({json:{enabled:server.offered}});
    if(path==="auth/entra/pending")return server.pending?route.fulfill({json:server.pending}):route.fulfill({status:404});
    if(request.method()==="POST"){
      expect(request.headers()["x-csrf-token"]).toBe("synthetic-csrf");
      const body=request.postDataJSON();
      server.writes.push({path,body});
      const answer=server.post(path,body);
      return route.fulfill(answer.json===undefined?{status:answer.status}:{status:answer.status,json:answer.json});
    }
    const found=server.get(path);
    return found===undefined?route.fulfill({status:404}):route.fulfill({json:found});
  });
  await page.goto(address);
  return server;
}

test("the sign-in page offers Microsoft only when the server does",async({page})=>{
  await portal(page,{offered:false});
  await expect(button(page,"Sign in")).toBeVisible();
  await expect(button(page,"Sign in with Microsoft")).toHaveCount(0);
});

test("signing in with Microsoft goes where the server says",async({page})=>{
  const server=await portal(page,{post:()=>({status:200,json:{url:"http://127.0.0.1:4173/?authorize=synthetic"}})});
  await button(page,"Sign in with Microsoft").click();
  await page.waitForURL("**/?authorize=synthetic");
  expect(server.writes).toEqual([{path:"auth/entra/start",body:{}}]);
});

test("a person of several organizations chooses one",async({page})=>{
  const server=await portal(page,{pending:{step:"choose",entraTenantId:directory,entraObjectId:person,
    organizations:[{id:tenantId,name:"Contoso"},{id:other,name:"Fabrikam"}]},
    post:()=>{server.me=entra;return {status:204};}},"/?entra=choose");
  await expect(page.getByRole("heading",{name:"Choose the organization"})).toBeVisible();
  // The outcome is read once and leaves the address.
  await expect(page).toHaveURL("http://127.0.0.1:4173/");
  await button(page,"Fabrikam").click();
  await expect(page.getByRole("banner")).toContainText("maria");
  expect(server.writes).toEqual([{path:"auth/entra/select",body:{organizationId:other}}]);
});

test("a platform second factor is asked after Microsoft",async({page})=>{
  let refused=true;
  const server=await portal(page,{pending:{step:"code",entraTenantId:directory,entraObjectId:person,organizations:[]},
    post:()=>{if(refused){refused=false;return {status:401,json:{code:"mfa_invalid"}};}server.me=entra;return {status:204};}},"/?entra=code");
  await page.getByLabel("Authenticator or recovery code",{exact:true}).fill("123456");
  await button(page,"Verify code").click();
  await expect(page.getByRole("alert")).toHaveText("Code not accepted. Wait for the next code in your app, or use an unused recovery code.");
  await page.getByLabel("Authenticator or recovery code",{exact:true}).fill("654321");
  await button(page,"Verify code").click();
  await expect(page.getByRole("banner")).toContainText("maria");
  expect(server.writes.map(x=>x.body)).toEqual([{code:"123456"},{code:"654321"}]);
});

test("a stranger is told which identifiers to give to an administrator",async({page})=>{
  const server=await portal(page,{pending:{step:"unknown",entraTenantId:directory,entraObjectId:person,organizations:[]}},"/?entra=unknown");
  await expect(page.getByText("has no access here yet",{exact:false})).toBeVisible();
  await expect(page.getByText(person,{exact:false})).toBeVisible();
  await expect(page.getByText(directory,{exact:false})).toBeVisible();
  await button(page,"Back to sign-in").click();
  await expect(button(page,"Sign in with Microsoft")).toBeVisible();
  // What was left to do is given up on the server too.
  expect(server.writes).toEqual([{path:"auth/entra/cancel",body:{}}]);
});

test("a failed Microsoft sign-in says so, in Italian too",async({page})=>{
  await portal(page,{},"/?entra=failed");
  await expect(page.getByRole("alert")).toHaveText("Sign-in with Microsoft did not succeed. Try again.");
  await button(page,"Italiano").click();
  await expect(page.getByRole("alert")).toHaveText("L’accesso con Microsoft non è riuscito. Riprova.");
  await expect(button(page,"Accedi con Microsoft")).toBeVisible();
});

const allowance={tagCode:"email_sent",includedQuantity:1000,usedQuantity:1015,remainingQuantity:0,billableQuantity:15,
  periodStart:"2026-12-15T00:00:00+00:00",periodEnd:"2027-01-15T00:00:00+00:00"};
const meter={meter:"email",tagCode:"email_sent",allowance,reportedUnits:1012,pendingUnits:5};
const days=[
  {date:"2026-12-25",tags:[{meter:"email",tagCode:"email_sent",quantity:1015,includedQuantity:1000,billableQuantity:15,ratedPau:30.1235},
      {meter:null,tagCode:"other_tag",quantity:2,includedQuantity:null,billableQuantity:null,ratedPau:null}],
    usageEvent:{quantity:123.548387,dimension:"agic-pau",status:"accepted"}},
  {date:"2026-12-24",tags:[{meter:"email",tagCode:"email_sent",quantity:10,includedQuantity:10,billableQuantity:0,ratedPau:0}],usageEvent:null}];
const subscription={subscriptionId:"sub-1",state:"active",planId:"business",seats:null,isTest:true,isFreeTrial:false,
  termStart:"2026-12-15T00:00:00+00:00",termEnd:"2027-12-15T00:00:00+00:00",statusCheckedAt:"2026-12-26T08:00:00+00:00",statusError:null,
  meters:[meter],billed:true,usageReadAt:"2026-12-26T08:00:00+00:00",days,
  reports:[{meter:"email",tagCode:"email_sent",quantity:3,createdAt:"2026-12-26T07:59:00+00:00",reportedAt:null,error:"http_500",rating:null},
    {meter:"email",tagCode:"email_sent",quantity:7,createdAt:"2026-12-26T07:00:00+00:00",reportedAt:"2026-12-26T07:00:02+00:00",error:null,
      rating:{ratedPau:14.0001,includedQuantity:0,billableQuantity:7,remainingQuantity:0}}]};
const shows=(changes:object)=>({me:entra,get:(path:string)=>path==="marketplace/subscription"?{...subscription,...changes}:undefined});

test("an organization sees its plan, its allowance and what was reported",async({page})=>{
  await portal(page,shows({}));
  await expect(button(page,"Marketplace section")).toHaveCount(0);
  await button(page,"Subscription section").click();
  await expect(page.getByRole("heading",{level:1})).toHaveText("Subscription and usage");
  const main=page.getByRole("main");
  for(const text of ["Plan: business","Status: Active","Test purchase","Included in the plan: 1,000","Used: 1,015","Remaining: 0",
    "Beyond the plan: 15","Reported for billing in this period: 1,012","Accepted, not reported yet: 5",
    "Each recipient of an accepted message counts as one email."])
    await expect(main.getByText(text,{exact:false}).first()).toBeVisible();
  await expect(main.getByText("not accepted yet, will be sent again",{exact:false})).toBeVisible();
  await button(page,"Italiano").click();
  for(const text of ["Piano: business","Stato: Attivo","Incluse nel piano: 1.000","Accettate, non ancora comunicate: 5"])
    await expect(main.getByText(text,{exact:false}).first()).toBeVisible();
});

// Every figure of cost is the billing service's, as it gave it: nothing is rounded or added up.
test("an organization sees the cost of each day and report as the billing service gave it",async({page})=>{
  await portal(page,shows({}));
  await button(page,"Subscription section").click();
  const main=page.getByRole("main");
  for(const text of ["Cost by day","Emails: 1,015 · Included in the plan: 1,000 · Beyond the plan: 15 · Cost: 30.1235 PAU",
    "other_tag: 2 · Cost: not yet rated","Emails: 10 · Included in the plan: 10 · Beyond the plan: 0 · Cost: 0 PAU",
    "Reported to Microsoft for this day: 123.548387 PAU (accepted)"])
    await expect(main.getByText(text,{exact:false}).first()).toBeVisible();
  await expect(main.getByText(/· 7 · sent · Cost: 14\.0001 PAU/)).toBeVisible();
  await expect(main.getByText(/· 3 · not accepted yet, will be sent again · Cost: not yet rated/)).toBeVisible();
  // 30.1235 + 0: no total is made here.
  await expect(main.getByText("44.1236",{exact:false})).toHaveCount(0);
  await button(page,"Italiano").click();
  for(const text of ["Costo per giorno","Email: 1.015 · Incluse nel piano: 1.000 · Oltre il piano: 15 · Costo: 30,1235 PAU",
    "other_tag: 2 · Costo: non ancora valorizzato","Comunicato a Microsoft per questo giorno: 123,548387 PAU (accettato)"])
    await expect(main.getByText(text,{exact:false}).first()).toBeVisible();
});

// The billing service's days and term are UTC dates: a browser west of Greenwich must not move them a day back.
test.describe("west of Greenwich",()=>{
  test.use({timezoneId:"America/New_York"});
  test("the dates of the billing service are not moved",async({page})=>{
    await portal(page,shows({}));
    await button(page,"Subscription section").click();
    const main=page.getByRole("main");
    for(const text of ["12/25/2026","12/24/2026","Current term: 12/15/2026 – 12/15/2027",
      "Period of these figures: 12/15/2026 – 1/15/2027"])
      await expect(main.getByText(text,{exact:true})).toBeVisible();
    await expect(main.getByText("12/23/2026",{exact:false})).toHaveCount(0);
  });
});

// The status of a cancelled subscription is read no more: what was charged after it would be out of date (013-AC-23).
test("a cancelled subscription shows no charged amount that is no longer read",async({page})=>{
  await portal(page,shows({state:"unsubscribed",isTest:false,fee:{accrual:"upfront_subscription_month",monthlyPau:2900,
    accruedPau:0,periodStart:allowance.periodStart,periodEnd:allowance.periodEnd}}));
  await button(page,"Subscription section").click();
  const card=page.getByTestId("subscription-fee");
  await expect(card.getByText("Monthly fee: 2,900 PAU",{exact:true})).toBeVisible();
  await expect(card.getByText("What was charged is under Cost by day.",{exact:true})).toBeVisible();
  await expect(card.getByText("Charged so far",{exact:false})).toHaveCount(0);
  await expect(card.getByText("The charged amount is updated",{exact:false})).toHaveCount(0);
  await button(page,"Italiano").click();
  await expect(card.getByText("Quanto è stato addebitato è in Costo per giorno.",{exact:true})).toBeVisible();
  await expect(card.getByText("Addebitato finora",{exact:false})).toHaveCount(0);
});

// The figures of the plan are read no more after a cancellation: kept ones can miss the last emails (013-AC-29).
test("a cancelled subscription shows no included or remaining figures",async({page})=>{
  await portal(page,shows({state:"unsubscribed"}));
  await button(page,"Subscription section").click();
  const main=page.getByRole("main");
  await expect(main.getByText("The figures of the plan are not updated after a cancellation. See Cost by day.",{exact:true})).toBeVisible();
  await expect(main.getByText("Reported for billing in this period: 1,012",{exact:true})).toBeVisible();
  for(const text of ["Included in the plan: ","Used: ","Remaining: ","Period of these figures"])
    await expect(main.getByText(new RegExp("^"+text))).toHaveCount(0);
  await button(page,"Italiano").click();
  await expect(main.getByText("Dopo l’annullamento i dati del piano non vengono più aggiornati. Vedi Costo per giorno.",{exact:true})).toBeVisible();
  await expect(main.getByText(/^Rimanenti: /)).toHaveCount(0);
});

// The billing service has no bundle for the plan: what was read for the previous plan no longer holds.
test("figures of a previous plan are not shown when the billing service has none for this one",async({page})=>{
  await portal(page,shows({planId:"other",statusError:"license_not_found",
    fee:{accrual:"upfront_subscription_month",monthlyPau:2900,accruedPau:0,periodStart:allowance.periodStart,periodEnd:allowance.periodEnd}}));
  await button(page,"Subscription section").click();
  const main=page.getByRole("main");
  await expect(main.getByText("The figures of the plan are not available yet.",{exact:true})).toBeVisible();
  await expect(page.getByTestId("subscription-fee")).toHaveCount(0);
  await expect(main.getByText(/^Remaining: /)).toHaveCount(0);
});

test("the platform operator sees no figures of a plan that are out of date",async({page})=>{
  const listed={organizationId:other,planId:"business",isTest:false,problem:null,confirmError:null,statusCheckedAt:null,reportError:null,
    usageReadError:null,billed:true,usageReadAt:null,pending:[],lost:[],allowances:[allowance],days:[]};
  await portal(page,{me:{...identity,isPlatformAdministrator:true,marketplace:{subscription:false}},
    get:path=>path==="marketplace/subscriptions"?[
      {...listed,subscriptionId:"sub-1",organizationName:"Fabrikam",state:"unsubscribed",statusError:null},
      {...listed,subscriptionId:"sub-2",organizationName:"Contoso",state:"active",statusError:"license_not_found"}]:undefined});
  await button(page,"Marketplace section").click();
  const main=page.getByRole("main");
  await expect(main.getByText("license_not_found",{exact:false})).toBeVisible();
  await expect(main.getByText("Contoso",{exact:true})).toBeVisible();
  await expect(main.getByText("Remaining: ",{exact:false})).toHaveCount(0);
});

// After moving to a plan billed on consumption, what the month already owed is still shown; no fee accrues (013-AC-29).
test("a plan without a fee does not say how a fee is charged",async({page})=>{
  await portal(page,shows({isTest:false,fee:{accrual:"daily_prorated",monthlyPau:0,accruedPau:2900,
    periodStart:allowance.periodStart,periodEnd:allowance.periodEnd}}));
  await button(page,"Subscription section").click();
  const card=page.getByTestId("subscription-fee");
  await expect(card.getByText("Charged so far in this period: 2,900 PAU",{exact:true})).toBeVisible();
  await expect(card.getByText("The fee is charged day by day.",{exact:true})).toHaveCount(0);
});

test("before the billing service has rated anything the portal says so",async({page})=>{
  await portal(page,shows({days:[],usageReadAt:null,reports:[],billed:null}));
  await button(page,"Subscription section").click();
  const main=page.getByRole("main");
  await expect(main.getByText("Not yet rated.",{exact:true})).toBeVisible();
  await button(page,"Italiano").click();
  await expect(main.getByText("Non ancora valorizzato.",{exact:true})).toBeVisible();
});

test("a subscription the billing service does not bill says so",async({page})=>{
  await portal(page,shows({billed:false}));
  await button(page,"Subscription section").click();
  await expect(page.getByText("The billing service does not bill this subscription (test or trial).",{exact:true})).toBeVisible();
});

// Usage of a stopped subscription (013-AC-27, AC-28): what the billing service will never take, and what it billed late.
test("an organization sees what will not be billed and what was billed late",async({page})=>{
  await portal(page,shows({days:[{date:"2026-12-25",tags:[],usageEvent:{quantity:124,status:"accepted",latePau:12.5}},
      {date:"2026-12-24",tags:[],usageEvent:{quantity:9,status:"accepted",latePau:0}}],
    reports:[{meter:"email",tagCode:"email_sent",quantity:2,createdAt:"2026-12-26T07:59:00+00:00",reportedAt:null,
      error:"subscription_not_active",rating:null,lost:true}]}));
  await button(page,"Subscription section").click();
  const main=page.getByRole("main");
  await expect(main.getByText(/· 2 · not billed: reported too late/)).toBeVisible();
  // What is never billed has no cost to wait for.
  await expect(main.getByText("reported too late · Cost",{exact:false})).toHaveCount(0);
  await expect(main.getByText("Includes usage reported late: 12.5 PAU",{exact:true})).toBeVisible();
  await expect(main.getByText("reported late: 0 PAU",{exact:false})).toHaveCount(0);
  await button(page,"Italiano").click();
  await expect(main.getByText(/· 2 · non fatturata: comunicata troppo tardi/)).toBeVisible();
  await expect(main.getByText("Comprende consumi comunicati in ritardo: 12,5 PAU",{exact:true})).toBeVisible();
});

test("the platform operator sees what will never be billed",async({page})=>{
  await portal(page,{me:{...identity,isPlatformAdministrator:true,marketplace:{subscription:false}},
    get:path=>path==="marketplace/subscriptions"?[
      {subscriptionId:"sub-1",organizationId:other,organizationName:"Fabrikam",state:"unsubscribed",planId:"business",isTest:false,
        problem:null,confirmError:null,statusError:null,statusCheckedAt:null,reportError:null,usageReadError:null,billed:true,
        usageReadAt:null,pending:[],allowances:[],days:[],lost:[{meter:"email",units:3,oldestAt:"2026-12-26T07:00:00+00:00"}]}]:undefined});
  await button(page,"Marketplace section").click();
  const main=page.getByRole("main");
  await expect(main.getByText("Emails that will not be billed (reported too late): 3",{exact:false})).toBeVisible();
  await button(page,"Italiano").click();
  await expect(main.getByText("Email che non saranno fatturate (comunicate troppo tardi): 3",{exact:false})).toBeVisible();
});

// Another billable item needs no new screen.
test("every meter of the subscription is shown",async({page})=>{
  await portal(page,shows({meters:[meter,{meter:"storage",tagCode:"storage_gb",allowance:null,reportedUnits:4,pendingUnits:1}]}));
  await button(page,"Subscription section").click();
  const main=page.getByRole("main");
  for(const text of ["storage_gb","Reported for billing in this period: 4","Accepted, not reported yet: 1"])
    await expect(main.getByText(text,{exact:true}).first()).toBeVisible();
});

for(const [state,help] of [["suspended","Sending is stopped. You can still sign in, read and receive."],
  ["unsubscribed","your data is kept for at least 30 days"],["pending","The purchase is being confirmed."]])
  test(`a ${state} subscription says what it means`,async({page})=>{
    await portal(page,shows({state,statusCheckedAt:null,meters:[{...meter,allowance:null}]}));
    await button(page,"Subscription section").click();
    await expect(page.getByText(help,{exact:false})).toBeVisible();
    await expect(page.getByText("The figures of the plan are not available yet.",{exact:false})).toBeVisible();
  });

// The billing service answers no allowance for a plan billed on consumption only.
test("a plan without included emails says so instead of waiting for figures",async({page})=>{
  await portal(page,shows({planId:"payg",meters:[{...meter,allowance:null}]}));
  await button(page,"Subscription section").click();
  const main=page.getByRole("main");
  await expect(main.getByText("The plan includes no emails in advance.",{exact:true})).toBeVisible();
  await expect(main.getByText("Reported for billing in this period: 1,012",{exact:true})).toBeVisible();
  await expect(main.getByText("not available yet",{exact:false})).toHaveCount(0);
  await button(page,"Italiano").click();
  await expect(main.getByText("Il piano non include email prestabilite.",{exact:true})).toBeVisible();
});

// The billing service can give the period of the allowance and no term of the subscription.
test("the period of the allowance is enough to count in",async({page})=>{
  await portal(page,shows({termStart:null,termEnd:null}));
  await button(page,"Subscription section").click();
  await expect(page.getByRole("main").getByText("Reported for billing in this period: 1,012",{exact:true})).toBeVisible();
});

// Without a term or an allowance there is no period to count in: the figure is the total.
test("without a period from the billing service the reported emails are a total",async({page})=>{
  await portal(page,shows({meters:[{...meter,allowance:null}],termStart:null,termEnd:null}));
  await button(page,"Subscription section").click();
  const main=page.getByRole("main");
  await expect(main.getByText("Reported for billing so far: 1,012",{exact:true})).toBeVisible();
  await expect(main.getByText("in this period",{exact:false})).toHaveCount(0);
  await button(page,"Italiano").click();
  await expect(main.getByText("Comunicate per la fatturazione finora: 1.012",{exact:true})).toBeVisible();
});

test("an organization without a subscription has no such section",async({page})=>{
  await portal(page,{me:{...identity,marketplace:{subscription:false}}});
  await expect(button(page,"Membership section")).toBeVisible();
  await expect(button(page,"Subscription section")).toHaveCount(0);
  await expect(button(page,"Marketplace section")).toHaveCount(0);
});

test("the platform operator sees every purchase and what is stuck",async({page})=>{
  await portal(page,{me:{...identity,isPlatformAdministrator:true,marketplace:{subscription:false}},
    get:path=>path==="marketplace/subscriptions"?[
      {subscriptionId:"sub-1",organizationId:other,organizationName:"Fabrikam",state:"pending",planId:"business",isTest:false,problem:null,
        confirmError:"activation_failed",statusError:null,statusCheckedAt:null,reportError:"http_429",usageReadError:"forbidden",
        billed:true,usageReadAt:null,pending:[{meter:"email",units:5,oldestAt:"2026-12-26T07:00:00+00:00"}],allowances:[allowance],
        // A day with a fee and no usage has no tag.
        days:[...days.map(x=>({...x,tags:x.tags.map(({meter:_,...tag})=>tag)})),
          {date:"2026-12-23",tags:[],usageEvent:{quantity:93.548387,dimension:"agic-pau",status:"accepted"}}]},
      {subscriptionId:"sub-2",organizationId:null,organizationName:null,state:"pending",planId:null,isTest:false,problem:"missing_activated_by",
        confirmError:null,statusError:null,statusCheckedAt:null,reportError:null,usageReadError:null,billed:null,usageReadAt:null,
        pending:[],allowances:[],days:[]}]:undefined});
  await button(page,"Marketplace section").click();
  await expect(page.getByRole("heading",{level:1})).toHaveText("Marketplace subscriptions");
  const main=page.getByRole("main");
  for(const text of ["Fabrikam","Being activated","Emails waiting to be reported: 5","activation_failed","http_429",
    "The purchase did not say who bought it, so no organization was created.","email_sent: Beyond the plan: 15 · Remaining: 0",
    "2026-12-25 · email_sent: 1,015 · Cost: 30.1235 PAU","2026-12-25 · other_tag: 2 · Cost: not yet rated",
    "Reported to Microsoft for this day: 123.548387 PAU (accepted)","The figures of cost could not be read","Cost: not yet rated",
    "2026-12-23 · Reported to Microsoft for this day: 93.548387 PAU (accepted)"])
    await expect(main.getByText(text,{exact:false}).first()).toBeVisible();
});

test("an administrator adds a colleague by object ID and resets their second verification without a password",async({page})=>{
  let members:object[]=[{id,tenantId,username:"maria",enabled:true,mustChangePassword:false,isPlatformAdministrator:false,entra:true}];
  const server=await portal(page,{me:entra,
    get:path=>path.endsWith("/current")?{id:tenantId,name:"Contoso",createdAt:"2026-01-01T00:00:00Z"}
      :path.endsWith("/administrators")?members:undefined,
    post:(path)=>{
      if(path.endsWith("/administrators/entra")){const added={id:other,tenantId,username:"luca",enabled:true,mustChangePassword:false,isPlatformAdministrator:false,entra:true};
        members=[...members,added];return {status:201,json:added};}
      return {status:204};
    }});
  await button(page,"Membership section").click();
  await page.getByLabel("Object ID of the colleague",{exact:true}).fill("not-an-id");
  await expect(button(page,"Add colleague")).toBeDisabled();
  await page.getByLabel("Object ID of the colleague",{exact:true}).fill(person);
  await page.getByLabel("Name or email (a label only)",{exact:true}).fill("luca@contoso.test");
  await button(page,"Add colleague").click();
  await expect(page.getByText("Colleague added: luca",{exact:false})).toBeVisible();
  const row=page.getByText("luca",{exact:true}).locator("..");
  await expect(row.getByText("Signs in with Microsoft",{exact:false})).toBeVisible();
  await row.getByRole("button",{name:"Reset second verification",exact:true}).click();
  await expect(page.getByLabel("New temporary password",{exact:true})).toHaveCount(0);
  await page.getByLabel("Your authenticator or recovery code",{exact:true}).fill("123456");
  await button(page,"Confirm reset").click();
  await expect(page.getByText("Second verification reset for: luca",{exact:false})).toBeVisible();
  expect(server.writes).toEqual([
    {path:"organizations/current/administrators/entra",body:{objectId:person,label:"luca@contoso.test"}},
    {path:"organizations/current/administrators/"+other+"/reset",body:{temporaryPassword:null,code:"123456"}}]);
});

test("an account of Microsoft has no password to change",async({page})=>{
  await portal(page,{me:entra,get:path=>path==="auth/mfa"?{enrolled:false,recoveryCodesRemaining:0}:undefined});
  await button(page,"Account section").click();
  await expect(page.getByText("You sign in with your Microsoft account. There is no password here.",{exact:false})).toBeVisible();
  await expect(page.getByLabel("Current password",{exact:true})).toHaveCount(0);
  await expect(button(page,"Replace authenticator")).toHaveCount(0);
});

test("a test send refused for the subscription says why",async({page})=>{
  const sender={id:other,domainId:person,address:"noreply@example.com",enabled:true,version:0,displayName:null,profileVersion:0};
  await portal(page,{me:entra,
    get:path=>path==="email/senders"?[sender]:path==="email/messages"?{items:[],next:null}:path==="marketplace/subscription"?{...subscription,state:"suspended"}:undefined,
    post:()=>({status:409,json:{code:"subscription_inactive"}})});
  await button(page,"Messages section").click();
  const form=page.getByTestId("test-form");
  await form.getByLabel("Send to",{exact:true}).fill("owner@example.org");
  await form.getByRole("button",{name:"Send test email",exact:true}).click();
  await expect(page.getByText("Sending is stopped because the subscription is not active.",{exact:false})).toBeVisible();
  await button(page,"Open Subscription and usage").click();
  await expect(page.getByRole("heading",{level:1})).toHaveText("Subscription and usage");
});
