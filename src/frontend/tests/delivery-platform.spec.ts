import {test,expect} from "@playwright/test";
const platform="22222222-2222-4222-8222-222222222222",tenant="33333333-3333-4333-8333-333333333333";
const identity={id:"11111111-1111-4111-8111-111111111111",tenantId:platform,username:"platform",mustChangePassword:false,isPlatformAdministrator:true};
const password="synthetic-platform-password";

test("the platform administrator saves and tests the platform relay and limits an organization",async({page})=>{
 const writes:{path:string;body:unknown}[]=[];
 let publicBaseUrl:string|null=null;
 let relay:unknown=null,revision=0,allowed=["platform_relay","tenant_relay"],policyRevision=0;
 await page.route("**/api/admin/**",async route=>{
   const req=route.request(),path=new URL(req.url()).pathname;
   if(path.endsWith("/auth/me"))return route.fulfill({json:identity});
   if(path.endsWith("/auth/csrf"))return route.fulfill({json:{token:"synthetic-csrf"}});
   if(req.method()==="POST"){
     expect(req.headers()["x-csrf-token"]).toBe("synthetic-csrf");
     const body=req.postDataJSON();writes.push({path,body});
     if(path.endsWith("/platform-relay/test"))return route.fulfill({json:{result:"ok"}});
     if(path.endsWith("/platform-relay")){relay={host:body.host,port:body.port,tls:body.tls,username:body.username,passwordSet:true};revision++;}
     if(path.endsWith("/organizations/"+tenant)){allowed=body.allowed;policyRevision++;}
   }
   if(path.endsWith("/delivery/unsubscribe")){
     if(req.method()==="POST")publicBaseUrl=req.postDataJSON().publicBaseUrl;
     return route.fulfill({json:{publicBaseUrl}});
   }
   if(path.endsWith("/delivery/feedback-providers"))return route.fulfill({json:{providers:[],addresses:[],bounceHost:null,version:0}});
   if(path.includes("/delivery/platform-relay"))return route.fulfill({json:{relay,returnPathMode:"sender",revision,source:relay?"portal":"deployment"}});
   if(path.endsWith("/delivery/organizations/"+tenant))return route.fulfill({json:{organizationId:tenant,allowed,selected:"tenant_relay",revision:policyRevision}});
   if(path.endsWith("/api/admin/organizations"))return route.fulfill({json:[{id:tenant,name:"Acme",createdAt:"2026-01-01T00:00:00Z",active:true}]});
   return route.fulfill({status:404});
 });
 await page.goto("/");
 const button=(name:string)=>page.getByRole("button",{name,exact:true});
 const field=(name:string)=>page.getByLabel(name,{exact:true});
 await button("Platform delivery section").click();
 await expect(page.getByText("No relay is saved here: the deployment's EmailSmtp settings are used.",{exact:true})).toBeVisible();
 await expect(button("Test platform relay")).toHaveCount(0);
 await field("Relay host").fill("smtp.example.com");
 await field("Relay port").fill("465");
 await button("TLS from connect").click();
 await field("Relay username").fill("platform-user");
 await field("Relay password").fill(password);
 await button("Aligned return path").click();
 await expect(page.getByTestId("return-path-help")).toBeVisible();
 await button("Sender address").click();
 await expect(page.getByTestId("return-path-help")).toHaveCount(0);
 await button("Save platform relay").click();
 await expect(page.getByText("The relay saved here is used.",{exact:true})).toBeVisible();
 await expect(field("Relay password")).toHaveValue("");
 await button("Test platform relay").click();
 await expect(page.getByText("Connection succeeded.",{exact:true})).toBeVisible();

 await button("Delivery options").click();
 await expect(page.getByText("Selected by the organization: Own SMTP relay",{exact:true})).toBeVisible();
 await button("Allow own SMTP relay ✓").click();
 await button("Save delivery options").click();
 await expect(page.getByText("Delivery options saved.",{exact:true})).toBeVisible();
 await expect(button("Allow own SMTP relay")).toBeVisible();
 await expect(page.getByText("Without it, messages asking for a hosted unsubscribe link are refused.")).toBeVisible();
 await field("Public address of this platform").fill(" https://mail.example.test ");
 await button("Save public address").click();
 await expect(page.getByText("Public address saved.",{exact:true})).toBeVisible();
 await expect(field("Public address of this platform")).toHaveValue("https://mail.example.test");
 expect(writes.pop()).toEqual({path:"/api/admin/email/delivery/unsubscribe",body:{publicBaseUrl:"https://mail.example.test"}});
 expect(writes).toEqual([
   {path:"/api/admin/email/delivery/platform-relay",body:{host:"smtp.example.com",port:465,tls:"implicit",username:"platform-user",password,returnPathMode:"sender",expectedRevision:0}},
   {path:"/api/admin/email/delivery/platform-relay/test",body:{}},
   {path:"/api/admin/email/delivery/organizations/"+tenant,body:{allowed:["platform_relay"],expectedRevision:0}}
 ]);
 expect(await page.evaluate(()=>JSON.stringify([localStorage,sessionStorage]))).not.toContain(password);
});

test("an organization administrator has no platform delivery section",async({page})=>{
 await page.route("**/api/admin/**",route=>route.fulfill({json:{...identity,isPlatformAdministrator:false}}));
 await page.goto("/");
 await expect(page.getByRole("button",{name:"Delivery section",exact:true})).toBeVisible();
 await expect(page.getByRole("button",{name:"Platform delivery section",exact:true})).toHaveCount(0);
});
