import {test,expect,Page} from "@playwright/test";

const identity={id:"11111111-1111-4111-8111-111111111111",tenantId:"22222222-2222-4222-8222-222222222222",username:"tenant",mustChangePassword:false,isPlatformAdministrator:false};
const senderId="44444444-4444-4444-8444-444444444444",url="https://mail.example.test",from="ops@ready.example.test";
const codes=["domain_verified","dns_proof","dkim_active","sender_enabled","api_key","transport","queue","retention","public_api","test_message"];
const steps=["organization","domain","dns","dkim","sender","key","transport","test"];

type Change=Record<string,[string,string?,string?]>;
function readiness(changes:Change={},extra:Record<string,unknown>={}){
 const checks=codes.map(code=>{
   const [state,reason,until]=changes[code]??["ok"];
   return {code,state,reason:reason??null,until:until??null};
 });
 const state=checks.some(x=>x.state==="blocked")?"blocked":checks.some(x=>x.state==="attention")?"attention":"ready";
 return {state,publicApiBaseUrl:url,exampleSenderId:senderId,exampleFrom:from,checks,...extra};
}
const fresh=()=>readiness({domain_verified:["blocked","no_domain"],dns_proof:["blocked","waiting"],dkim_active:["blocked","waiting"],
 sender_enabled:["blocked","waiting"],api_key:["blocked","waiting"],transport:["blocked","no_transport"],test_message:["attention","none_recent"]},{exampleSenderId:null,exampleFrom:null});
const untested=(extra:Record<string,unknown>={})=>readiness({test_message:["attention","none_recent"]},extra);

type Server={answer:unknown;status:number;reads:number};
async function backend(page:Page,answer:unknown){
 const server:Server={answer,status:200,reads:0};
 await page.route("**/api/admin/**",route=>{
   const path=new URL(route.request().url()).pathname;
   if(path.endsWith("/auth/me"))return route.fulfill({json:identity});
   if(path.endsWith("/email/readiness")){
     expect(route.request().method()).toBe("GET");server.reads++;
     return route.fulfill({status:server.status,json:server.answer});
   }
   return route.fulfill({status:404});
 });
 return server;
}
const button=(page:Page,name:string)=>page.getByRole("button",{name,exact:true});
const text=(page:Page,value:string)=>page.getByText(value,{exact:true});
const step=(page:Page,name:string)=>page.getByTestId("step-"+name);
const statuses=async(page:Page,expected:string[])=>{
 for(let i=0;i<steps.length;i++)await expect(step(page,steps[i]),steps[i]).toContainText("— "+expected[i]);
};
const stored=(page:Page)=>page.evaluate(async()=>JSON.stringify([localStorage,sessionStorage,document.cookie,location.href,
 (await indexedDB.databases()).length]));
const example=(page:Page)=>page.getByTestId("example-request");

test("a new organization sees what to do first and can go there",async({page})=>{
 await backend(page,fresh());
 await page.goto("/");
 await expect(text(page,"Sending: blocked")).toBeVisible();
 await statuses(page,["Done","Current step","Blocked","Blocked","Blocked","Blocked","Blocked","Blocked"]);
 await expect(step(page,"domain")).toContainText("Register a domain you own.");
 await expect(step(page,"dns")).toContainText("Finish the earlier steps first.");
 await expect(example(page)).toHaveCount(0);
 // What only waits for an earlier step is not listed again as something to act on.
 await expect(text(page,"Needs action")).toHaveCount(0);
 await button(page,"Open Domains").click();
 await expect(button(page,"Refresh domains")).toBeVisible();
});

test("the guide resumes from server state and stores nothing",async({page})=>{
 const server=await backend(page,fresh());
 await page.goto("/");
 await expect(step(page,"domain")).toContainText("Current step");
 const before=await stored(page);
 server.answer=readiness({domain_verified:["blocked","not_verified"],dns_proof:["blocked","waiting"],dkim_active:["blocked","waiting"],
   sender_enabled:["blocked","waiting"],api_key:["blocked","waiting"],test_message:["attention","none_recent"]},{exampleSenderId:null,exampleFrom:null});
 await page.reload();
 await statuses(page,["Done","Done","Current step","Blocked","Blocked","Blocked","Done","Blocked"]);
 await expect(step(page,"dns")).toContainText("Publish the TXT record shown for the domain, then verify it.");
 // Coming back to the overview reads it again.
 server.answer=readiness({sender_enabled:["blocked","no_sender"],api_key:["blocked","waiting"],test_message:["attention","none_recent"]},{exampleSenderId:null,exampleFrom:null});
 await button(page,"Domains section").click();
 await button(page,"Overview section").click();
 await statuses(page,["Done","Done","Done","Done","Current step","Blocked","Done","Blocked"]);
 await button(page,"Open Senders").click();
 await expect(button(page,"Refresh senders")).toBeVisible();
 server.answer=readiness({api_key:["blocked","no_key"],test_message:["attention","none_recent"]});
 await button(page,"Overview section").click();
 await statuses(page,["Done","Done","Done","Done","Done","Current step","Done","Blocked"]);
 await button(page,"Open API keys").click();
 await expect(button(page,"Refresh API keys")).toBeVisible();
 await button(page,"Overview section").click();
 server.answer=untested();
 await button(page,"Check again").click();
 await statuses(page,["Done","Done","Done","Done","Done","Done","Done","Current step"]);
 expect(await stored(page)).toBe(before);
});

test("a delivery method is chosen before the test message",async({page})=>{
 const server=await backend(page,readiness({transport:["blocked","no_transport"],test_message:["attention","none_recent"]}));
 await page.goto("/");
 await expect(text(page,"Sending: blocked")).toBeVisible();
 await statuses(page,["Done","Done","Done","Done","Done","Done","Current step","Blocked"]);
 await expect(step(page,"transport")).toContainText("Choose how email is sent. Messages are refused until you do.");
 await button(page,"Open Delivery").click();
 await expect(button(page,"Refresh delivery settings")).toBeVisible();
 server.answer=readiness({transport:["blocked","transport_not_allowed"],test_message:["attention","none_recent"]});
 await button(page,"Overview section").click();
 await expect(step(page,"transport")).toContainText("The platform operator no longer allows the chosen delivery method.");
});

test("an example request is offered for the first message and copied without a key",async({page})=>{
 await page.addInitScript(()=>{
   Object.defineProperty(navigator,"clipboard",{value:{writeText:async(value:string)=>{(window as any).copied=value;}}});
 });
 await backend(page,untested());
 await page.goto("/");
 await expect(text(page,"Sending: needs attention")).toBeVisible();
 await expect(step(page,"test")).toContainText("No message was accepted by the mail relay in the last 7 days.");
 await expect(example(page)).toContainText("'"+url+"/api/email/messages'");
 await button(page,"Copy Example request").click();
 const copied=await page.evaluate(()=>(window as any).copied as string);
 expect(copied).toContain("-H 'Authorization: Bearer YOUR_API_KEY'");
 expect(copied).toContain("-H 'Idempotency-Key: ");
 const body=JSON.parse(copied.slice(copied.indexOf("-d '")+4,copied.lastIndexOf("'")));
 expect(body).toEqual({senderId,from,recipients:["recipient@example.org"],subject:expect.any(String),textBody:expect.any(String)});
});

test("an address cannot break out of the quoted example",async({page})=>{
 await backend(page,untested({exampleFrom:"o'brien@ready.example.test",publicApiBaseUrl:null}));
 await page.goto("/");
 await expect(example(page)).toContainText("\"from\":\"o'\\''brien@ready.example.test\"");
 await expect(example(page)).toContainText("'https://YOUR_PUBLIC_API_HOST/api/email/messages'");
});

test("ready says what was checked and promises no delivery",async({page})=>{
 await backend(page,readiness());
 await page.goto("/");
 await expect(text(page,"Sending: ready")).toBeVisible();
 await statuses(page,steps.map(()=>"Done"));
 await expect(text(page,"Everything needed to send is in place and the mail relay accepted a message recently. This does not guarantee delivery or inbox placement.")).toBeVisible();
 await expect(example(page)).toBeVisible();
 await expect(page.getByText("Needs action",{exact:true})).toHaveCount(0);
});

test("a lapsing or held prerequisite is named with where to fix it",async({page})=>{
 const server=await backend(page,readiness({dns_proof:["attention","expiring","2026-03-01T10:00:00Z"],retention:["attention","disabled"]}));
 await page.goto("/");
 await expect(text(page,"Sending: needs attention")).toBeVisible();
 await statuses(page,steps.map(()=>"Done"));
 await expect(page.getByTestId("check-dns_proof")).toContainText("The ownership proof ends soon");
 await expect(page.getByTestId("check-dns_proof")).toContainText(await page.evaluate(()=>new Date("2026-03-01T10:00:00Z").toLocaleString("en")));
 await expect(page.getByTestId("check-retention")).toContainText("Ask the platform operator");
 await expect(page.getByTestId("check-retention").getByRole("button")).toHaveCount(0);
 await page.getByTestId("check-dns_proof").getByRole("button",{name:"Open Domains",exact:true}).click();
 await expect(button(page,"Refresh domains")).toBeVisible();

 server.answer=readiness({queue:["blocked","bounce_hold"]});
 await button(page,"Overview section").click();
 await expect(text(page,"Sending: blocked")).toBeVisible();
 await expect(page.getByTestId("check-queue")).toContainText("Sending is held after repeated bounces.");
 await page.getByTestId("check-queue").getByRole("button",{name:"Open Suppressions",exact:true}).click();
 await expect(button(page,"Refresh suppressions and hold")).toBeVisible();
});

test("an unusable answer is not shown and an ended session signs out",async({page})=>{
 const server=await backend(page,{...readiness(),checks:[{code:"<b>",state:"ok",reason:null,until:null}]});
 await page.goto("/");
 await expect(text(page,"Service unavailable. Try again.")).toBeVisible();
 await expect(page.getByText("Sending:",{exact:false})).toHaveCount(0);
 server.answer={code:"forbidden"};server.status=403;
 await button(page,"Check again").click();
 await expect(text(page,"You do not have permission for this action.")).toBeVisible();
 server.answer=readiness();server.status=200;
 await button(page,"Check again").click();
 await expect(text(page,"Sending: ready")).toBeVisible();
 server.answer={code:"unauthorized"};server.status=401;
 await button(page,"Check again").click();
 await expect(button(page,"Sign in")).toBeVisible();
 await expect(page.getByText("Sending:",{exact:false})).toHaveCount(0);
});

test("fits a narrow screen",async({page})=>{
 await page.setViewportSize({width:360,height:700});
 await backend(page,readiness({dns_proof:["attention","refresh_disabled","2026-03-01T10:00:00Z"],test_message:["attention","none_recent"]}));
 await page.goto("/");
 await expect(example(page)).toBeVisible();
 const outside=await page.evaluate(()=>Array.from(document.querySelectorAll("[data-testid], [data-testid] *, button, [role=button]"))
   .filter(e=>{const box=e.getBoundingClientRect();return box.width>0&&(box.left<-1||box.right>window.innerWidth+1||e.scrollWidth>e.clientWidth+1&&e.clientWidth>0);})
   .map(e=>e.textContent?.slice(0,60)));
 expect(outside).toEqual([]);
});

test("the guide is available in Italian",async({page})=>{
 await backend(page,fresh());
 await page.goto("/");
 await button(page,"Italiano").click();
 await expect(text(page,"Invio: bloccato")).toBeVisible();
 await expect(step(page,"domain")).toContainText("Dominio — Passo attuale");
 await expect(step(page,"domain")).toContainText("Registra un dominio di tua proprietà.");
 await expect(button(page,"Apri Domini")).toBeVisible();
});
