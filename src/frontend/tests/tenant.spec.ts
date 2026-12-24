import {test,expect} from "@playwright/test";
const tenantId="22222222-2222-4222-8222-222222222222";
const domainId="33333333-3333-4333-8333-333333333333";
const senderId="44444444-4444-4444-8444-444444444444";
const keyId="55555555-5555-4555-8555-555555555555";
test("tenant administration uses scoped routes and explicit revocation",async({page})=>{
 let domains:unknown[]=[];
 let senders:unknown[]=[];
 let revoked=false;
 let mutations=0;
 const domain={id:domainId,name:"example.test",txtName:"_rystem-verification.example.test",txtValue:"synthetic-proof",verified:false,verifiedUntil:null,claimed:false,enabled:true};
 await page.route("**/api/admin/**",async route=>{
   const request=route.request(),path=new URL(request.url()).pathname;
   if(path.endsWith("/auth/me")) return route.fulfill({json:{id:"11111111-1111-4111-8111-111111111111",tenantId,username:"tenant",mustChangePassword:false,isPlatformAdministrator:false}});
   if(path.endsWith("/auth/csrf")) return route.fulfill({json:{token:"synthetic-csrf"}});
   if(request.method()==="POST"){
     mutations++;
     expect(request.headers()["x-csrf-token"]).toBe("synthetic-csrf");
     expect(request.postDataJSON()).not.toHaveProperty("tenantId");
     if(path.endsWith("/domains")){
       expect(request.postDataJSON()).toEqual({name:"example.test"});
       domains=[domain];return route.fulfill({status:201,json:domain});
     }
     if(path.endsWith("/"+domainId+"/verify")){
       domains=[{...domain,verified:true,claimed:true}];return route.fulfill({json:domains[0]});
     }
     if(path.endsWith("/senders")){
       expect(request.postDataJSON()).toEqual({domainId,address:"sales@example.test"});
       senders=[{id:senderId,domainId,address:"sales@example.test",enabled:true,version:0,displayName:null,profileVersion:0}];
       return route.fulfill({status:201,json:senders[0]});
     }
     if(path.endsWith("/"+keyId+"/revoke")){revoked=true;return route.fulfill({status:204});}
   }
   if(path.endsWith("/domains")) return route.fulfill({json:domains});
   if(path.endsWith("/senders")) return route.fulfill({json:senders});
   if(path.endsWith("/api-keys")) return route.fulfill({json:[{id:keyId,name:"Synthetic integration",createdAt:"2026-01-01T00:00:00Z",grants:[{action:"email.send",target:"sender",targetId:senderId}],expiresAt:"2099-01-01T00:00:00Z",revokedAt:revoked?"2026-12-14T00:00:00Z":null,replacedBy:null}]});
   return route.fulfill({status:404});
 });
 await page.goto("/");
 await page.getByRole("button",{name:"Domains section",exact:true}).click();
 await page.getByLabel("Domain name",{exact:true}).fill("example.test");
 await page.getByRole("button",{name:"Register domain",exact:true}).click();
 await expect(page.getByText("synthetic-proof",{exact:true})).toBeVisible();
 await page.getByRole("button",{name:"Verify DNS",exact:true}).click();
 await expect(page.getByText("Verified · Enabled",{exact:true})).toBeVisible();
 await page.getByRole("button",{name:"Senders section",exact:true}).click();
 await page.getByRole("button",{name:"Load senders",exact:true}).click();
 await page.getByRole("button",{name:"example.test",exact:true}).click();
 await page.getByLabel("Sender address",{exact:true}).fill("sales@example.test");
 await page.getByRole("button",{name:"Create sender",exact:true}).click();
 await expect(page.getByText("sales@example.test",{exact:true})).toBeVisible();
 await page.getByRole("button",{name:"API keys section",exact:true}).click();
 await page.getByRole("button",{name:"Load API keys",exact:true}).click();
 await page.getByRole("button",{name:"Revoke key",exact:true}).click();
 expect(mutations).toBe(3);
 await page.getByRole("button",{name:"Cancel",exact:true}).click();
 expect(mutations).toBe(3);
 await page.getByRole("button",{name:"Revoke key",exact:true}).click();
 await page.getByRole("button",{name:"Confirm revocation",exact:true}).click();
 await expect(page.getByText("Revoked",{exact:true})).toBeVisible();
 expect(mutations).toBe(4);
 expect(await page.evaluate(()=>JSON.stringify([localStorage,sessionStorage]))).not.toContain("synthetic");
});
