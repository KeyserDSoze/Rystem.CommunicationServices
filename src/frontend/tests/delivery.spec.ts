import {test,expect,Page} from "@playwright/test";
const tenantId="22222222-2222-4222-8222-222222222222";
const identity={id:"11111111-1111-4111-8111-111111111111",tenantId,username:"tenant",mustChangePassword:false,isPlatformAdministrator:false};
const password="synthetic-relay-password";
const empty={selected:null,status:"not_configured",allowed:["platform_relay","tenant_relay"],relay:null,returnPathMode:"sender",retryWindowHours:120,revision:0};
const relay={host:"smtp.example.com",port:587,tls:"starttls",username:"relay-user",passwordSet:true};

async function portal(page:Page,initial:object,writes:{path:string;body:unknown}[],refusal?:string){
 let view:Record<string,unknown>={...initial};
 await page.route("**/api/admin/**",async route=>{
   const req=route.request(),path=new URL(req.url()).pathname;
   if(path.endsWith("/auth/me"))return route.fulfill({json:identity});
   if(path.endsWith("/auth/csrf"))return route.fulfill({json:{token:"synthetic-csrf"}});
   if(req.method()==="POST"){
     expect(req.headers()["x-csrf-token"]).toBe("synthetic-csrf");
     const body=req.postDataJSON();writes.push({path,body});
     if(path.endsWith("/transport/test"))return route.fulfill({json:{result:"authentication_failed"}});
     if(path.endsWith("/transport")){
       if(refusal)return route.fulfill({status:400,json:{code:refusal}});
       view={...view,selected:body.selected,status:"selected",retryWindowHours:body.retryWindowHours,revision:body.expectedRevision+1,
         relay:body.relay?relay:view.relay};
       return route.fulfill({json:view});
     }
   }
   if(path.endsWith("/email/transport"))return route.fulfill({json:view});
   return route.fulfill({status:404});
 });
 await page.goto("/");
 await page.getByRole("button",{name:"Delivery section",exact:true}).click();
}
const field=(page:Page,name:string)=>page.getByLabel(name,{exact:true});
const button=(page:Page,name:string)=>page.getByRole("button",{name,exact:true});

test("an administrator sets up its own relay, keeps the password and tests the connection",async({page})=>{
 const writes:{path:string;body:unknown}[]=[];
 await portal(page,empty,writes);
 await expect(page.getByTestId("delivery-status")).toHaveText("No delivery option is selected: messages are refused until you choose one.");
 await expect(button(page,"Save delivery settings")).toBeDisabled();
 await button(page,"Own SMTP relay").click();
 await field(page,"Relay host").fill("smtp.example.com");
 await field(page,"Relay username").fill("relay-user");
 await expect(button(page,"Save delivery settings")).toBeDisabled();
 await field(page,"Relay password").fill(password);
 await button(page,"Save delivery settings").click();
 await expect(page.getByText("Delivery settings saved.",{exact:true})).toBeVisible();
 await expect(field(page,"Relay password")).toHaveValue("");
 await expect(page.getByTestId("delivery-status")).toHaveText("Delivery option in use: Own SMTP relay");
 await expect(page.getByText(/A password is saved/)).toBeVisible();

 await field(page,"Keep retrying for (hours, 1–120)").fill("24");
 await button(page,"Save delivery settings").click();
 await expect(field(page,"Keep retrying for (hours, 1–120)")).toHaveValue("24");
 await button(page,"Test connection").click();
 await expect(page.getByText("The relay rejected the username or password.",{exact:true})).toBeVisible();
 await button(page,"Platform relay").click();
 await button(page,"Save delivery settings").click();
 await expect(page.getByTestId("delivery-status")).toHaveText("Delivery option in use: Platform relay");

 const settings={host:"smtp.example.com",port:587,tls:"starttls",username:"relay-user"};
 expect(writes).toEqual([
   {path:"/api/admin/email/transport",body:{selected:"tenant_relay",relay:{...settings,password},retryWindowHours:120,returnPathMode:"sender",expectedRevision:0}},
   {path:"/api/admin/email/transport",body:{selected:"tenant_relay",relay:settings,retryWindowHours:24,returnPathMode:"sender",expectedRevision:1}},
   {path:"/api/admin/email/transport/test",body:{}},
   {path:"/api/admin/email/transport",body:{selected:"platform_relay",relay:null,retryWindowHours:24,returnPathMode:"sender",expectedRevision:2}}
 ]);
 expect(await page.evaluate(()=>JSON.stringify([localStorage,sessionStorage]))).not.toContain(password);
});

test("a withdrawn option is reported, only allowed ones are offered and refusals are explained",async({page})=>{
 const writes:{path:string;body:unknown}[]=[];
 await portal(page,{...empty,selected:"tenant_relay",status:"not_allowed",allowed:["platform_relay"],relay,revision:3},writes,"relay_address_not_allowed");
 await expect(page.getByTestId("delivery-status")).toHaveText("The selected delivery option is no longer allowed by the platform operator: messages are refused until you choose another one.");
 await expect(button(page,"Own SMTP relay")).toHaveCount(0);
 await button(page,"Platform relay").click();
 await button(page,"Save delivery settings").click();
 await expect(page.getByRole("alert")).toHaveText("The relay address is not allowed. Use a relay reachable on a public address.");
 await page.getByRole("button",{name:"Italiano",exact:true}).click();
 await expect(page.getByRole("alert")).toHaveText("L’indirizzo del relay non è consentito. Usa un relay raggiungibile su un indirizzo pubblico.");
});

test("an answer that is not the contract is not shown",async({page})=>{
 await portal(page,{...empty,relay:{...relay,password:"leaked"},revision:-1},[]);
 await expect(page.getByRole("alert")).toHaveText("Service unavailable. Try again.");
 await expect(page.getByTestId("delivery-status")).toHaveCount(0);
});

test("the return path of an own relay is chosen, and the aligned one is explained",async({page})=>{
 const writes:{path:string;body:unknown}[]=[];
 await portal(page,{...empty,selected:"tenant_relay",status:"selected",relay,revision:2},writes,"return_path_unavailable");
 await expect(button(page,"Sender address")).toHaveAttribute("aria-pressed","true");
 await button(page,"Aligned return path").click();
 await expect(page.getByTestId("return-path-help")).toContainText("return-path MX and SPF records");
 await button(page,"Save delivery settings").click();
 await expect(page.getByRole("alert")).toHaveText("The aligned return path needs the platform's bounce host: the platform administrator sets it under direct delivery.");
 expect(writes[0].body).toMatchObject({returnPathMode:"aligned",expectedRevision:2});
 await button(page,"Platform relay").click();
 await expect(button(page,"Aligned return path")).toHaveCount(0);
});
