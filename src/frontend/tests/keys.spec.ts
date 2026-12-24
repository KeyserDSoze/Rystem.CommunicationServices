import {test,expect} from "@playwright/test";
const tenantId="22222222-2222-4222-8222-222222222222", senderId="44444444-4444-4444-8444-444444444444", groupId="66666666-6666-4666-8666-666666666666";
const id="55555555-5555-4555-8555-555555555555",nextId="77777777-7777-4777-8777-777777777777";
const secret=(id:string)=>"rystem_v1_"+id.replace(/-/g,"")+"."+"a".repeat(64);
const grants=[{action:"email.send",target:"sender",targetId:senderId},{action:"email.send",target:"group",targetId:groupId}];
const metadata={id,name:"Integration",createdAt:"2026-01-01T00:00:00Z",expiresAt:"2099-01-01T00:00:00Z",revokedAt:null,replacedBy:null,grants};
test("key issuance and deliberate rotation only disclose transient credentials",async({page})=>{
 let list:unknown[]=[];let writes=0,csrf=0;
 await page.route("**/api/admin/**",async route=>{
   const req=route.request(),path=new URL(req.url()).pathname;
   if(path.endsWith("/auth/me")) return route.fulfill({json:{id:"11111111-1111-4111-8111-111111111111",tenantId,username:"tenant",mustChangePassword:false,isPlatformAdministrator:false}});
   if(path.endsWith("/auth/csrf"))return route.fulfill({json:{token:"csrf-"+(++csrf)}});
   if(req.method()==="POST"){
     writes++;expect(req.headers()["x-csrf-token"]).toBe("csrf-"+writes);
     if(path.endsWith("/api-keys")){expect(req.postDataJSON()).toEqual({name:"Integration",lifetimeDays:30,grants});list=[metadata];return route.fulfill({status:201,json:{key:metadata,secret:secret(id)}});}
     if(path.endsWith("/"+id+"/rotate")){expect(req.postDataJSON()).toEqual({lifetimeDays:60});const replacement={...metadata,id:nextId};list=[{...metadata,revokedAt:"2026-12-14T00:00:00Z",replacedBy:nextId},replacement];return route.fulfill({status:201,json:{key:replacement,secret:secret(nextId)}});}
   }
   if(path.endsWith("/api-keys"))return route.fulfill({json:list});
   if(path.endsWith("/senders"))return route.fulfill({json:[{id:senderId,domainId:"33333333-3333-4333-8333-333333333333",address:"sales@example.test",enabled:true,version:0,displayName:null,profileVersion:0}]});
   if(path.endsWith("/sender-groups"))return route.fulfill({json:[{id:groupId,name:"Operations",enabled:true,version:0,senderIds:[senderId]}]});
   return route.fulfill({status:404});
 });
 await page.goto("/");
 await page.getByRole("button",{name:"API keys section",exact:true}).click();
 await page.getByRole("button",{name:"New API key",exact:true}).click();
 await page.getByLabel("Key name",{exact:true}).fill("Integration");
 await page.getByRole("button",{name:"sales@example.test",exact:true}).click();
 await page.getByRole("button",{name:"Operations",exact:true}).click();
 await page.getByRole("button",{name:"Issue key",exact:true}).click();
 await expect(page.getByText(secret(id),{exact:true})).toBeVisible();
 expect(await page.evaluate(()=>JSON.stringify([localStorage,sessionStorage]))).not.toContain("rystem_v1_");
 await page.getByRole("button",{name:"Hide credential permanently",exact:true}).click();
 await expect(page.getByText(secret(id),{exact:true})).toHaveCount(0);
 await page.getByRole("button",{name:"Refresh API keys",exact:true}).click();
 await page.getByRole("button",{name:"Rotate key",exact:true}).click();
 expect(writes).toBe(1);
 await page.getByLabel("Lifetime (days, 1–365)",{exact:true}).fill("60");
 await page.getByRole("button",{name:"Confirm rotation",exact:true}).click();
 await expect(page.getByText(secret(nextId),{exact:true})).toBeVisible();
 await page.reload();
 await expect(page.getByText(secret(nextId),{exact:true})).toHaveCount(0);
 expect(writes).toBe(2);
});
