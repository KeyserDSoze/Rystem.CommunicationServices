import {test,expect} from "@playwright/test";
const platform="22222222-2222-4222-8222-222222222222",id="33333333-3333-4333-8333-333333333333";
const password="synthetic-only-temporary-password";
test("platform creates tenant and confirms lifecycle changes",async({page})=>{
 let created=false,active=true,writes=0;
 const org={id,name:"Example organization",createdAt:"2026-01-01T00:00:00Z"};
 await page.route("**/api/admin/**",async route=>{
   const req=route.request(),path=new URL(req.url()).pathname;
   if(path.endsWith("/auth/me"))return route.fulfill({json:{id:"11111111-1111-4111-8111-111111111111",tenantId:platform,username:"platform",mustChangePassword:false,isPlatformAdministrator:true}});
   if(path.endsWith("/auth/csrf"))return route.fulfill({json:{token:"synthetic-csrf"}});
   if(req.method()==="POST"){
     writes++;expect(req.headers()["x-csrf-token"]).toBe("synthetic-csrf");
     if(path.endsWith("/organizations")){expect(req.postDataJSON()).toEqual({name:org.name,username:"tenant-admin",initialPassword:password});created=true;return route.fulfill({status:201,json:org});}
     if(path.endsWith("/"+id+"/active")){expect(req.postDataJSON()).toEqual({active:!active});active=!active;return route.fulfill({status:204});}
   }
   if(path.endsWith("/organizations"))return route.fulfill({json:[{...org,id:platform,name:"Platform",active:true},...(created?[{...org,active}]:[])]});
   return route.fulfill({status:404});
 });
 await page.goto("/");
 await page.getByRole("button",{name:"Organizations section",exact:true}).click();
 await expect(page.getByRole("button",{name:"Refresh API keys",exact:true})).toHaveCount(0);
 await page.getByLabel("Organization name",{exact:true}).fill(org.name);
 await page.getByLabel("Initial administrator username",{exact:true}).fill("tenant-admin");
 await page.getByLabel("Temporary password",{exact:true}).fill(password);
 await page.getByLabel("Confirm temporary password",{exact:true}).fill(password);
 await page.getByRole("button",{name:"Create organization",exact:true}).click();
 await expect(page.getByText(id,{exact:true})).toBeVisible();
 await expect(page.getByLabel("Temporary password",{exact:true})).toHaveValue("");
 await page.getByRole("button",{name:"Dismiss",exact:true}).click();
 await page.getByRole("button",{name:"Refresh organizations",exact:true}).click();
 await expect(page.getByRole("button",{name:"Suspend organization",exact:true})).toHaveCount(1);
 await page.getByRole("button",{name:"Suspend organization",exact:true}).click();expect(writes).toBe(1);
 await page.getByRole("button",{name:"Confirm suspension",exact:true}).click();
 await expect(page.getByText("Suspended organization",{exact:true})).toBeVisible();
 await page.getByRole("button",{name:"Reactivate organization",exact:true}).click();
 await page.getByRole("button",{name:"Confirm reactivation",exact:true}).click();
 await expect(page.getByText("Active organization",{exact:true})).toHaveCount(2);
 expect(writes).toBe(3);
 expect(await page.evaluate(()=>JSON.stringify([localStorage,sessionStorage]))).not.toContain(password);
});
